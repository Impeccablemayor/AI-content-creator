"use client";

import Link from "next/link";
import { ApiClientError } from "@/lib/api/client";
import { useSession } from "@/components/session/session-provider";
import { Badge, EmptyState, ErrorState } from "@/components/ui/primitives";
import {
  useAudienceProfile,
  useBrandProfile,
  useContentIdeas,
  useContentPosts,
  useContentStrategy,
  useCurrentWorkspace,
} from "@/lib/queries/hooks";
import type { ContentPostStatus } from "@/lib/api/models";

const workflow = [
  { title: "Strategy", description: "Define the brand, audience, and content direction.", href: "/strategy", step: "01" },
  { title: "Ideas", description: "Generate and review opportunities grounded in that context.", href: "/content/ideas", step: "02" },
  { title: "Drafts", description: "Write, evaluate, and approve platform-ready content.", href: "/content/drafts", step: "03" },
  { title: "Publishing", description: "Schedule approved work and follow its backend status.", href: "/content/calendar", step: "04" },
];

function countStatus(status: ContentPostStatus, posts: Array<{ status: ContentPostStatus }>): number {
  return posts.filter((post) => post.status === status).length;
}

function foundationState(
  query: { isPending: boolean; isSuccess: boolean; isError: boolean; error: unknown },
  notFoundCode: string,
): { label: string; tone: "positive" | "warning" | "negative" } {
  if (query.isPending) return { label: "Checking", tone: "warning" };
  if (query.isSuccess) return { label: "Configured", tone: "positive" };
  if (
    query.isError &&
    query.error instanceof ApiClientError &&
    query.error.status === 404 &&
    query.error.code === notFoundCode
  ) {
    return { label: "Needs setup", tone: "warning" };
  }
  return { label: "Unavailable", tone: "negative" };
}

function formatDate(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? "Date unavailable"
    : new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(date);
}

export default function HomePage() {
  const { session } = useSession();
  const workspaceId = session?.workspaceId ?? "";
  const workspace = useCurrentWorkspace(workspaceId);
  const posts = useContentPosts(workspaceId);
  const ideas = useContentIdeas(workspaceId);
  const brand = useBrandProfile(workspaceId);
  const audience = useAudienceProfile(workspaceId);
  const strategy = useContentStrategy(workspaceId);
  const postItems = posts.data ?? [];
  const ideasPending = ideas.isPending;
  const foundations = [
    { label: "Brand", state: foundationState(brand, "BRAND_PROFILE_NOT_FOUND") },
    { label: "Audience", state: foundationState(audience, "AUDIENCE_PROFILE_NOT_FOUND") },
    { label: "Strategy", state: foundationState(strategy, "CONTENT_STRATEGY_NOT_FOUND") },
  ];
  const scheduled = postItems
    .filter((post) => post.status === "Scheduled" && post.scheduledAt)
    .sort((left, right) => (left.scheduledAt ?? "").localeCompare(right.scheduledAt ?? ""))
    .slice(0, 5);

  return (
    <main className="ideas-page">
      <header
        className="ideas-page-heading gradient-mesh motion-fade-in"
        style={{
          borderRadius: 20,
          padding: "36px 32px 28px",
          marginBottom: 16,
          border: "1px solid var(--border-1)",
          borderBottom: "1px solid var(--border-1)",
        }}
      >
        <div className="flex flex-wrap items-end justify-between gap-5 motion-fade-up">
          <div>
            <p className="eyebrow">MAYORX / WORKSPACE</p>
            <h1 className="mt-3 text-[clamp(34px,4.1vw,58px)] font-medium leading-[1.02] tracking-[-0.065em] text-[var(--text-1)]">
              A clear line from strategy to publish.
            </h1>
            <p className="ideas-page-intro">
              {workspace.data
                ? `Active workspace · ${workspace.data.name}`
                : "Your content work, in one place."}
            </p>
          </div>
        </div>
        <div className="foundations motion-stagger mt-7">
          {foundations.map(({ label, state }) => (
            <div key={label} className="foundation-item">
              <span className="foundation-label">{label} foundation</span>
              <Badge tone={state.tone}>{state.label}</Badge>
            </div>
          ))}
        </div>
      </header>

      <section className="grid gap-8 border-b border-[var(--border-1)] py-7 md:grid-cols-[0.75fr_1.25fr]" aria-labelledby="content-at-a-glance">
        <div>
          <p className="eyebrow">LIVE WORKSPACE STATE</p>
          <h2 id="content-at-a-glance" className="mt-2 text-xl font-medium tracking-[-0.04em] text-[var(--text-1)]">
            Content at a glance
          </h2>
          <p className="mt-2 max-w-sm text-sm leading-6 text-[var(--text-3)]">
            Counts are derived from the current workspace&apos;s real idea and post responses.
          </p>
        </div>
        {posts.isPending ? (
          <p className="text-sm text-[var(--text-3)]" role="status">Loading workspace content…</p>
        ) : posts.isError ? (
          <ErrorState message={posts.error.message} onRetry={() => void posts.refetch()} />
        ) : (
          <dl className="stat-tiles motion-stagger">
            {(["Draft", "Approved", "Scheduled", "Published", "Rejected"] as ContentPostStatus[]).map((status) => (
              <div className="stat-tile" key={status}>
                <dt className="stat-tile-label">{status}</dt>
                <dd className="stat-tile-value">{countStatus(status, postItems)}</dd>
              </div>
            ))}
            <div className="stat-tile">
              <dt className="stat-tile-label">Ideas to review</dt>
              <dd className="stat-tile-value">
                {ideasPending ? "…" : ideas.isError ? "—" : ideas.data.filter((idea) => idea.status === "Suggested").length}
              </dd>
            </div>
          </dl>
        )}
      </section>

      {ideas.isError ? (
        <p className="border-b border-[var(--border-2)] py-3 text-xs text-[var(--danger)]" role="status">
          Idea counts are unavailable: {ideas.error.message}
          <button type="button" className="ml-2 underline" onClick={() => void ideas.refetch()}>Retry</button>
        </p>
      ) : null}

      <section className="grid gap-7 border-b border-[var(--border-1)] py-7 lg:grid-cols-[0.72fr_1.28fr]" aria-labelledby="workflow-heading">
        <div>
          <p className="eyebrow">THE WORKFLOW</p>
          <h2 id="workflow-heading" className="mt-2 text-xl font-medium tracking-[-0.04em] text-[var(--text-1)]">
            Move the work forward
          </h2>
          <p className="mt-2 max-w-sm text-sm leading-6 text-[var(--text-3)]">
            Each step opens its workspace with the relevant drafts, decisions, or schedule.
          </p>
        </div>
        <ol className="workflow-steps motion-stagger m-0 list-none p-0">
          {workflow.map((step) => (
            <li key={step.href}>
              <Link href={step.href} className="workflow-step">
                <span className="workflow-step-number">{step.step}</span>
                <span className="workflow-step-title">{step.title}</span>
                <span className="workflow-step-description">{step.description}</span>
              </Link>
            </li>
          ))}
        </ol>
      </section>

      <section className="pt-7" aria-labelledby="scheduled-content">
        <div className="flex flex-wrap items-end justify-between gap-3 pb-4">
          <div>
            <p className="eyebrow">PUBLISHING QUEUE</p>
            <h2 id="scheduled-content" className="mt-2 text-xl font-medium tracking-[-0.04em] text-[var(--text-1)]">
              Next scheduled
            </h2>
          </div>
          <Link className="text-xs font-medium text-[var(--accent-500)] underline underline-offset-4" href="/content/calendar">
            Open publishing
          </Link>
        </div>
        {posts.isSuccess && scheduled.length === 0 ? (
          <EmptyState
            title="Nothing is scheduled yet"
            description="Once a draft is approved, schedule it in the publishing workspace."
            action={<Link className="button button-secondary" href="/content/drafts">Review drafts</Link>}
          />
        ) : posts.isSuccess ? (
          <ul className="queue-list">
            {scheduled.map((post) => (
              <li key={post.id} className="queue-row">
                <p className="queue-row-primary m-0">
                  {post.content || post.hook || "Content text unavailable"}
                </p>
                <p className="queue-row-meta m-0">
                  <span className="queue-row-platform">{post.platform}</span>
                  <span>{formatDate(post.scheduledAt ?? post.createdAt)}</span>
                </p>
              </li>
            ))}
          </ul>
        ) : null}
      </section>
    </main>
  );
}
