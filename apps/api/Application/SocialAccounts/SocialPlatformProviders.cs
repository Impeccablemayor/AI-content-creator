using System.Text.Json;
using Api.Configuration;
using Api.Domain.Enums;

namespace Api.Application.SocialAccounts;

public sealed class LinkedInSocialPlatformProvider : OAuthSocialPlatformProvider
{
    private readonly string _profileEndpoint;

    public LinkedInSocialPlatformProvider(
        HttpClient client,
        LinkedInOptions options)
        : base(
            client,
            options,
            options.AuthorizationEndpoint,
            options.TokenEndpoint)
    {
        _profileEndpoint = options.ProfileEndpoint;
    }

    public override ContentPlatform Platform => ContentPlatform.LinkedIn;

    public override async Task<SocialAccountProfile> GetProfileAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var document = await GetProfileDocumentAsync(
            accessToken,
            _profileEndpoint,
            query: null,
            cancellationToken);
        var root = document.RootElement;

        var subject = ReadString(root, "sub");
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new SocialProviderRequestException(
                "LinkedIn did not return a subject identifier for the connected account.");
        }

        return new SocialAccountProfile(
            subject,
            ReadString(root, "email"),
            ReadString(root, "name"),
            ReadString(root, "picture"));
    }
}

/// <summary>
/// Facebook connects through a Page: the user authorises their account, the
/// provider lists Pages they can publish to, and the first one is stored as
/// the social account. The Page access token returned by <c>/me/accounts</c>
/// is what later publish and metrics calls use — it is a Page token, not the
/// user token, which is why it is stored as the access token.
/// </summary>
/// <remarks>
/// A deployment where the connected user manages no Pages is rejected here
/// rather than later, since posting to a user timeline through the Graph API
/// is not supported for third-party apps.
/// </remarks>
public sealed class FacebookSocialPlatformProvider : OAuthSocialPlatformProvider
{
    private readonly FacebookOptions _options;

    public FacebookSocialPlatformProvider(
        HttpClient client,
        FacebookOptions options)
        : base(
            client,
            options,
            options.AuthorizationEndpoint,
            options.TokenEndpoint)
    {
        _options = options;
    }

    public override ContentPlatform Platform => ContentPlatform.Facebook;

    public override async Task<SocialAccountProfile> GetProfileAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var accounts = await GetProfileDocumentAsync(
            accessToken,
            _options.AccountsEndpoint,
            "?fields=id,name,access_token",
            cancellationToken);

        if (!accounts.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw new SocialProviderRequestException(
                "Facebook did not return the Pages for the connected account.");
        }

        foreach (var page in data.EnumerateArray())
        {
            var pageId = ReadString(page, "id");
            var pageToken = ReadString(page, "access_token");
            if (string.IsNullOrWhiteSpace(pageId) || string.IsNullOrWhiteSpace(pageToken))
            {
                continue;
            }

            // The stored access token is the Page token so the publisher and
            // metrics provider do not need to re-fetch it on every call.
            return new SocialAccountProfile(
                pageId,
                ReadString(page, "name"),
                ReadString(page, "name"),
                null,
                PageAccessToken: pageToken);
        }

        throw new SocialProviderRequestException(
            "Facebook did not return a Page the connected account can publish to.");
    }
}

public sealed class XSocialPlatformProvider : OAuthSocialPlatformProvider
{
    private const string ProfileQuery = "?user.fields=username,profile_image_url";

    private readonly string _profileEndpoint;

    public XSocialPlatformProvider(
        HttpClient client,
        XOptions options)
        : base(
            client,
            options,
            options.AuthorizationEndpoint,
            options.TokenEndpoint)
    {
        _profileEndpoint = options.ProfileEndpoint;
    }

    public override ContentPlatform Platform => ContentPlatform.X;

    public override async Task<SocialAccountProfile> GetProfileAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var document = await GetProfileDocumentAsync(
            accessToken,
            _profileEndpoint,
            ProfileQuery,
            cancellationToken);

        if (!document.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object)
        {
            throw new SocialProviderRequestException(
                "X did not return account data for the connected user.");
        }

        var id = ReadString(data, "id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new SocialProviderRequestException(
                "X did not return an account identifier for the connected user.");
        }

        var username = ReadString(data, "username");

        return new SocialAccountProfile(
            id,
            username,
            ReadString(data, "name"),
            string.IsNullOrWhiteSpace(username) ? null : $"https://x.com/{username}");
    }
}
