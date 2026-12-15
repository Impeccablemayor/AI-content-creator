using System.Diagnostics;
using System.Text.Json;
using Api.Application.AI;
using Api.Application.AI.Models;
using Api.Application.AI.Prompts;
using Api.Application.Authentication;
using Api.Application.ContentEvaluation;
using Api.Application.ContentIdeas;
using Api.Application.Scheduling;
using Api.Application.AuditLogs;
using Api.Application.ContentPosts;
using Api.Contracts.ContentPost;
using Api.Configuration;
using Api.Domain.Entities;
using Api.Domain.Enums;
using Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Api.Application.Services;

public sealed class ContentPostService : IContentPostService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly AppDbContext _dbContext;
    private readonly CurrentUserService _currentUser;
    private readonly IAuditLogService _auditLog;
    private readonly IAiProvider _aiProvider;
    private readonly IAiRunRecorder _aiRunRecorder;
    private readonly ContentPostPromptBuilder _promptBuilder;
    private readonly ContentEvaluationPromptBuilder _evaluationPromptBuilder;
    private readonly ContentRepetitionDetector _repetitionDetector;
    private readonly IScheduledPostStore _scheduledPostStore;
    private readonly ILogger<ContentPostService> _logger;
    private readonly AiOptions _aiOptions;
    private readonly ContentQualityOptions _contentQualityOptions;
    private readonly SchedulingOptions _schedulingOptions;

    public ContentPostService(
        AppDbContext dbContext,
        CurrentUserService currentUser,
        IAuditLogService auditLog,
        IAiProvider aiProvider,
        IAiRunRecorder aiRunRecorder,
        ContentPostPromptBuilder promptBuilder,
        ContentEvaluationPromptBuilder evaluationPromptBuilder,
        ContentRepetitionDetector repetitionDetector,
        IScheduledPostStore scheduledPostStore,
        ILogger<ContentPostService> logger,
        IOptions<AiOptions> aiOptions,
        IOptions<ContentQualityOptions> contentQualityOptions,
        IOptions<SchedulingOptions> schedulingOptions)
    {
        _dbContext = dbContext;
        _currentUser = currentUser;
        _auditLog = auditLog;
        _aiProvider = aiProvider;
        _aiRunRecorder = aiRunRecorder;
        _promptBuilder = promptBuilder;
        _evaluationPromptBuilder = evaluationPromptBuilder;
        _repetitionDetector = repetitionDetector;
        _scheduledPostStore = scheduledPostStore;
        _logger = logger;
        _aiOptions = aiOptions.Value;
        _contentQualityOptions = contentQualityOptions.Value;
        _schedulingOptions = schedulingOptions.Value;
    }

    public async Task<ContentPostResponse?> GenerateFromIdeaAsync(
        Guid contentIdeaId,
        GenerateContentPostRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Platform) ||
            request.Platform is not (ContentPlatform.LinkedIn or ContentPlatform.X or ContentPlatform.Facebook))
        {
            throw new InvalidContentPostRequestException(
                "Only LinkedIn, X, and Facebook posts can be generated.");
        }

        var workspaceId = _currentUser.WorkspaceId;
        var idea = await _dbContext.ContentIdeas.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == contentIdeaId && item.WorkspaceId == workspaceId,
                cancellationToken);
        if (idea is null)
        {
            return null;
        }

        if (idea.Status != ContentIdeaStatus.Approved)
        {
            throw new ContentIdeaInvalidStatusException();
        }

        var existingPost = await FindExistingPostAsync(
            workspaceId,
            contentIdeaId,
            request.Platform,
            cancellationToken);
        if (existingPost is not null)
        {
            return Map(existingPost);
        }

        var validated = await GenerateWithProviderAsync(
            idea,
            request.Platform,
            "generation",
            cancellationToken);

        var now = DateTime.UtcNow;
        var post = CreatePost(
            workspaceId,
            idea.Id,
            request.Platform,
            validated,
            now);

        _dbContext.ContentPosts.Add(post);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsDuplicatePlatformPost(exception))
        {
            var duplicate = await FindExistingPostAsync(
                workspaceId,
                contentIdeaId,
                request.Platform,
                cancellationToken);
            if (duplicate is not null)
            {
                return Map(duplicate);
            }

            throw;
        }

        return Map(post);
    }

    public async Task<IReadOnlyList<ContentPostResponse>> GetAsync(
        ContentPostStatus? status,
        ContentPlatform? platform,
        CancellationToken cancellationToken = default)
    {
        var workspaceId = _currentUser.WorkspaceId;
        var query = _dbContext.ContentPosts.AsNoTracking()
            .Where(post => post.WorkspaceId == workspaceId);

        if (status is not null)
        {
            query = query.Where(post => post.Status == status);
        }

        if (platform is not null)
        {
            query = query.Where(post => post.Platform == platform);
        }

        var posts = await query
            .OrderByDescending(post => post.CreatedAt)
            .ToListAsync(cancellationToken);

        return posts.Select(Map).ToList();
    }

    public async Task<ContentPostResponse?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var workspaceId = _currentUser.WorkspaceId;
        var post = await _dbContext.ContentPosts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == id && item.WorkspaceId == workspaceId,
                cancellationToken);

        return post is null ? null : Map(post);
    }

    public async Task<ContentPostResponse?> UpdateAsync(
        Guid id,
        UpdateContentPostRequest request,
        CancellationToken cancellationToken = default)
    {
        var post = await FindTrackedPostAsync(id, cancellationToken);
        if (post is null)
        {
            return null;
        }

        if (!ContentPostStatusTransitions.CanEdit(post.Status))
        {
            throw new InvalidContentPostTransitionException(
                $"Only draft content posts can be edited, but this post is {post.Status}.");
        }

        var validated = ContentPostGenerationValidator.ValidateEdited(
            new ContentPostGenerationResult
            {
                Platform = post.Platform.ToString(),
                Content = request.Content,
                Hook = request.Hook,
                CallToAction = request.CallToAction,
                Hashtags = request.Hashtags?.Select(hashtag => (string?)hashtag).ToList(),
                ContentType = request.ContentType.ToString(),
                StorytellingStructure = request.StorytellingStructure
            },
            post.Platform);

        Apply(post, validated, DateTime.UtcNow);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Map(post);
    }

    public async Task<ContentPostResponse?> RegenerateAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var post = await FindTrackedPostAsync(id, cancellationToken);
        if (post is null)
        {
            return null;
        }

        if (!ContentPostStatusTransitions.CanRegenerate(post.Status))
        {
            throw new InvalidContentPostTransitionException(
                $"Only draft or rejected content posts can be regenerated, but this post is {post.Status}.");
        }

        var workspaceId = _currentUser.WorkspaceId;
        var idea = await _dbContext.ContentIdeas.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == post.ContentIdeaId && item.WorkspaceId == workspaceId,
                cancellationToken);
        if (idea is null)
        {
            return null;
        }

        var validated = await GenerateWithProviderAsync(
            idea,
            post.Platform,
            "regeneration",
            cancellationToken);

        Apply(post, validated, DateTime.UtcNow);
        post.Status = ContentPostStatus.Draft;
        await _dbContext.SaveChangesAsync(cancellationToken);

        return Map(post);
    }

    public Task<ContentPostResponse?> ApproveAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            id,
            ContentPostStatusTransitions.CanApprove,
            ContentPostStatus.Approved,
            AuditAction.ContentApproved,
            "Only draft content posts can be approved.",
            cancellationToken);

    public Task<ContentPostResponse?> RejectAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            id,
            ContentPostStatusTransitions.CanReject,
            ContentPostStatus.Rejected,
            AuditAction.ContentRejected,
            "Only draft content posts can be rejected.",
            cancellationToken);

    public async Task<ContentPostResponse?> ScheduleAsync(
        Guid id,
        ScheduleContentPostRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var workspaceId = _currentUser.WorkspaceId;
        var post = await FindTrackedPostAsync(id, cancellationToken);
        if (post is null)
        {
            return null;
        }

        if (!ContentPostStatusTransitions.CanSchedule(post.Status))
        {
            throw new InvalidContentPostTransitionException(
                "Only approved content posts can be scheduled, and a scheduled post " +
                $"can only be rescheduled. This post is {post.Status}.");
        }

        var scheduledAt = request.ScheduledAt.UtcDateTime;
        if (scheduledAt <= DateTime.UtcNow)
        {
            throw new InvalidContentPostScheduleTimeException(
                "ScheduledAt must be in the future.");
        }

        var claimExpiry = ScheduledPostClaimPolicy.ResolveClaimExpiry(
            TimeSpan.FromMinutes(_schedulingOptions.ClaimExpiryMinutes));

        // The write is conditional: it only takes effect while the post is still
        // approved or scheduled and holds no un-expired publish claim. A reschedule
        // can therefore never clear the claim of an in-flight publish.
        await using var transaction =
            await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        if (!await _scheduledPostStore.TryScheduleAsync(
            id,
            workspaceId,
            scheduledAt,
            DateTime.UtcNow,
            claimExpiry,
            cancellationToken))
        {
            var current = await FindTrackedPostAsync(id, cancellationToken);
            if (current is null)
            {
                return null;
            }

            if (!ContentPostStatusTransitions.CanSchedule(current.Status))
            {
                throw new InvalidContentPostTransitionException(
                    "Only approved content posts can be scheduled, and a scheduled post " +
                    $"can only be rescheduled. This post is {current.Status}.");
            }

            throw new InvalidContentPostTransitionException(
                "This post is currently being published and cannot be rescheduled. " +
                "Refresh and try again.");
        }

        // Queued, not saved: the row is written by the same SaveChanges as the
        // audit entry, inside the transaction that also took the conditional
        // schedule write.
        await _auditLog.RecordAsync(
            AuditAction.ScheduleCreated,
            "ContentPost",
            post.Id,
            null,
            new
            {
                status = ContentPostStatus.Scheduled.ToString(),
                scheduledAt
            },
            cancellationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await GetAsync(id, cancellationToken);
    }

    private async Task<ContentPostResponse?> TransitionAsync(
        Guid id,
        Func<ContentPostStatus, bool> isAllowed,
        ContentPostStatus target,
        AuditAction auditAction,
        string rejectionMessage,
        CancellationToken cancellationToken)
    {
        var post = await FindTrackedPostAsync(id, cancellationToken);
        if (post is null)
        {
            return null;
        }

        if (!isAllowed(post.Status))
        {
            throw new InvalidContentPostTransitionException(
                $"{rejectionMessage} This post is {post.Status}.");
        }

        var previous = post.Status;

        post.Status = target;
        post.UpdatedAt = DateTime.UtcNow;

        // Queued, not saved: the row is written by the single SaveChanges below
        // so the audit entry and the status change share one transaction.
        await _auditLog.RecordAsync(
            auditAction,
            "ContentPost",
            post.Id,
            new { status = previous.ToString() },
            new { status = target.ToString() },
            cancellationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);

        return Map(post);
    }

    private Task<ContentPost?> FindTrackedPostAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var workspaceId = _currentUser.WorkspaceId;
        return _dbContext.ContentPosts
            .SingleOrDefaultAsync(
                post => post.Id == id && post.WorkspaceId == workspaceId,
                cancellationToken);
    }

    private async Task<ContentPostGenerationResult> GenerateWithProviderAsync(
        ContentIdea idea,
        ContentPlatform platform,
        string operation,
        CancellationToken cancellationToken)
    {
        var (brand, audience, strategy) = await LoadGenerationContextAsync(
            idea.WorkspaceId,
            cancellationToken);

        var startedAt = Stopwatch.GetTimestamp();
        _logger.LogInformation(
            "Content post {Operation} started for idea {ContentIdeaId}, platform {Platform}, provider {Provider}, model {Model}.",
            operation,
            idea.Id,
            platform,
            _aiOptions.Provider,
            _aiOptions.Model);

        try
        {
            var prompt = _promptBuilder.Build(
                brand,
                audience,
                strategy,
                idea,
                platform,
                DateTimeOffset.UtcNow);
            var generatedJson = await _aiProvider.GenerateAsync(
                ContentPostSystemPrompt.Value,
                prompt,
                ContentPostResponseSchema.Value,
                cancellationToken);

            ContentPostGenerationResult? generated;
            try
            {
                generated = JsonSerializer.Deserialize<ContentPostGenerationResult>(
                    generatedJson,
                    JsonOptions);
            }
            catch (JsonException)
            {
                throw new InvalidAiResponseException(
                    "The AI response was not valid structured JSON.");
            }

            var validated = ContentPostGenerationValidator.ValidateAndNormalize(
                generated,
                platform);

            await _aiRunRecorder.RecordSuccessAsync(
                AIRunType.ContentGeneration,
                ContentPostSystemPrompt.Version,
                Stopwatch.GetElapsedTime(startedAt),
                new
                {
                    contentIdeaId = idea.Id,
                    platform = platform.ToString(),
                    operation
                },
                cancellationToken);

            _logger.LogInformation(
                "Content post {Operation} succeeded for idea {ContentIdeaId}, platform {Platform}, provider {Provider}, model {Model} in {DurationMilliseconds} ms.",
                operation,
                idea.Id,
                platform,
                _aiOptions.Provider,
                _aiOptions.Model,
                (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

            return validated;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _aiRunRecorder.RecordFailureAsync(
                AIRunType.ContentGeneration,
                ContentPostSystemPrompt.Version,
                Stopwatch.GetElapsedTime(startedAt),
                exception,
                new
                {
                    contentIdeaId = idea.Id,
                    platform = platform.ToString(),
                    operation
                },
                cancellationToken);

            _logger.LogWarning(
                "Content post {Operation} failed for idea {ContentIdeaId}, platform {Platform}, provider {Provider}, model {Model} after {DurationMilliseconds} ms with {FailureType}.",
                operation,
                idea.Id,
                platform,
                _aiOptions.Provider,
                _aiOptions.Model,
                (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                exception.GetType().Name);
            throw;
        }
    }

    public async Task<ContentEvaluationResponse?> EvaluateAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var workspaceId = _currentUser.WorkspaceId;
        var post = await _dbContext.ContentPosts.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == id && item.WorkspaceId == workspaceId,
                cancellationToken);
        if (post is null)
        {
            return null;
        }

        var idea = await _dbContext.ContentIdeas.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.Id == post.ContentIdeaId && item.WorkspaceId == workspaceId,
                cancellationToken);
        if (idea is null)
        {
            return null;
        }

        var (brand, audience, strategy) = await LoadGenerationContextAsync(
            workspaceId,
            cancellationToken);

        var repetitionCandidates = await _dbContext.ContentPosts.AsNoTracking()
            .Where(candidate => candidate.WorkspaceId == workspaceId &&
                candidate.Platform == post.Platform &&
                candidate.Id != post.Id)
            .ToListAsync(cancellationToken);

        var repetition = _repetitionDetector.Evaluate(
            post.Content,
            repetitionCandidates,
            _contentQualityOptions.RepetitionSimilarityThreshold);

        var startedAt = Stopwatch.GetTimestamp();
        _logger.LogInformation(
            "Content post evaluation started for post {ContentPostId}, idea {ContentIdeaId}, platform {Platform}, provider {Provider}, model {Model}.",
            post.Id,
            idea.Id,
            post.Platform,
            _aiOptions.Provider,
            _aiOptions.Model);

        ContentEvaluationResult evaluated;
        try
        {
            var prompt = _evaluationPromptBuilder.Build(
                brand,
                audience,
                strategy,
                idea,
                post);
            var evaluationJson = await _aiProvider.GenerateAsync(
                ContentEvaluationSystemPrompt.Value,
                prompt,
                ContentEvaluationResponseSchema.Value,
                cancellationToken);

            ContentEvaluationResult? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<ContentEvaluationResult>(
                    evaluationJson,
                    JsonOptions);
            }
            catch (JsonException)
            {
                throw new ContentEvaluationFailedException(
                    "The AI evaluation was unusable. The response was not valid structured JSON.");
            }

            evaluated = ContentEvaluationValidator.ValidateAndNormalize(parsed);

            await _aiRunRecorder.RecordSuccessAsync(
                AIRunType.QualityEvaluation,
                ContentEvaluationSystemPrompt.Version,
                Stopwatch.GetElapsedTime(startedAt),
                new
                {
                    contentPostId = post.Id,
                    contentIdeaId = idea.Id,
                    platform = post.Platform.ToString()
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await _aiRunRecorder.RecordFailureAsync(
                AIRunType.QualityEvaluation,
                ContentEvaluationSystemPrompt.Version,
                Stopwatch.GetElapsedTime(startedAt),
                exception,
                new
                {
                    contentPostId = post.Id,
                    contentIdeaId = idea.Id,
                    platform = post.Platform.ToString()
                },
                cancellationToken);

            _logger.LogWarning(
                "Content post evaluation failed for post {ContentPostId}, provider {Provider}, model {Model} after {DurationMilliseconds} ms with {FailureType}.",
                post.Id,
                _aiOptions.Provider,
                _aiOptions.Model,
                (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds,
                exception.GetType().Name);
            throw;
        }

        _logger.LogInformation(
            "Content post evaluation succeeded for post {ContentPostId}, provider {Provider}, model {Model} in {DurationMilliseconds} ms.",
            post.Id,
            _aiOptions.Provider,
            _aiOptions.Model,
            (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

        var overallScore = ContentEvaluationScoring.CalculateOverallScore(evaluated);

        return new ContentEvaluationResponse
        {
            ContentPostId = post.Id,
            OverallScore = overallScore,
            Recommendation = ContentEvaluationScoring.Recommend(overallScore).ToString(),
            Passed = ContentEvaluationScoring.Passes(
                overallScore,
                _contentQualityOptions.PassThreshold),
            PassThreshold = _contentQualityOptions.PassThreshold,
            Dimensions = new ContentEvaluationDimensionsResponse
            {
                StrategicFit = evaluated.StrategicFit!.Value,
                AudienceFit = evaluated.AudienceFit!.Value,
                HookStrength = evaluated.HookStrength!.Value,
                Value = evaluated.Value!.Value,
                Clarity = evaluated.Clarity!.Value,
                Originality = evaluated.Originality!.Value,
                Storytelling = evaluated.Storytelling!.Value,
                PlatformFit = evaluated.PlatformFit!.Value,
                VoiceMatch = evaluated.VoiceMatch!.Value,
                FactualReliability = evaluated.FactualReliability!.Value
            },
            Strengths = evaluated.Strengths!,
            Issues = evaluated.Issues!,
            Repetition = new ContentRepetitionResponse
            {
                IsRepetitive = repetition.IsRepetitive,
                Similarity = repetition.Similarity,
                SimilarToContentPostId = repetition.SimilarToContentPostId,
                Threshold = repetition.Threshold
            }
        };
    }

    private async Task<(BrandProfile Brand, AudienceProfile Audience, ContentStrategy Strategy)>
        LoadGenerationContextAsync(
            Guid workspaceId,
            CancellationToken cancellationToken)
    {
        var brand = await _dbContext.BrandProfiles.AsNoTracking()
            .SingleOrDefaultAsync(profile => profile.WorkspaceId == workspaceId, cancellationToken);
        var audience = await _dbContext.AudienceProfiles.AsNoTracking()
            .SingleOrDefaultAsync(profile => profile.WorkspaceId == workspaceId, cancellationToken);
        var strategy = await _dbContext.ContentStrategies.AsNoTracking()
            .SingleOrDefaultAsync(profile => profile.WorkspaceId == workspaceId, cancellationToken);

        if (brand is null || audience is null || strategy is null)
        {
            throw new ContentIdeaContextIncompleteException();
        }

        return (brand, audience, strategy);
    }
    private static ContentPost CreatePost(
        Guid workspaceId,
        Guid contentIdeaId,
        ContentPlatform platform,
        ContentPostGenerationResult validated,
        DateTime now) => new()
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            ContentIdeaId = contentIdeaId,
            Platform = platform,
            Status = ContentPostStatus.Draft,
            Content = validated.Content!,
            Hook = validated.Hook!,
            CallToAction = validated.CallToAction!,
            Hashtags = validated.Hashtags!.Select(hashtag => hashtag!).ToList(),
            ContentType = Enum.Parse<ContentType>(validated.ContentType!, ignoreCase: true),
            StorytellingStructure = validated.StorytellingStructure!,
            CreatedAt = now,
            UpdatedAt = now
        };

    private static void Apply(
        ContentPost post,
        ContentPostGenerationResult validated,
        DateTime now)
    {
        post.Content = validated.Content!;
        post.Hook = validated.Hook!;
        post.CallToAction = validated.CallToAction!;
        post.Hashtags = validated.Hashtags!.Select(hashtag => hashtag!).ToList();
        post.ContentType = Enum.Parse<ContentType>(validated.ContentType!, ignoreCase: true);
        post.StorytellingStructure = validated.StorytellingStructure!;
        post.UpdatedAt = now;
    }

    private Task<ContentPost?> FindExistingPostAsync(
        Guid workspaceId,
        Guid contentIdeaId,
        ContentPlatform platform,
        CancellationToken cancellationToken) =>
        _dbContext.ContentPosts.AsNoTracking()
            .SingleOrDefaultAsync(
                post => post.WorkspaceId == workspaceId &&
                    post.ContentIdeaId == contentIdeaId &&
                    post.Platform == platform,
                cancellationToken);

    private static bool IsDuplicatePlatformPost(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgresException &&
                postgresException.SqlState == PostgresErrorCodes.UniqueViolation &&
                postgresException.ConstraintName == "IX_ContentPosts_ContentIdeaId_Platform")
            {
                return true;
            }
        }

        return false;
    }

    private static ContentPostResponse Map(ContentPost post) => new()
    {
        Id = post.Id,
        ContentIdeaId = post.ContentIdeaId,
        Platform = post.Platform.ToString(),
        Status = post.Status.ToString(),
        Content = post.Content,
        Hook = post.Hook,
        CallToAction = post.CallToAction,
        Hashtags = post.Hashtags,
        ContentType = post.ContentType.ToString(),
        StorytellingStructure = post.StorytellingStructure,
    ScheduledAt = post.ScheduledAt,
    PublishedAt = post.PublishedAt,
    PublishFailureReason = post.PublishFailureReason?.ToString(),
    CreatedAt = post.CreatedAt,
        UpdatedAt = post.UpdatedAt
    };
}
