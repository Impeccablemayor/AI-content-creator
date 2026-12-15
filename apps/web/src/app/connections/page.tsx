"use client";

import { useState } from "react";
import { ApiClientError } from "@/lib/api/client";
import type { ContentPlatform, SocialAccount } from "@/lib/api/models";
import { useSession } from "@/components/session/session-provider";
import {
  Badge,
  Button,
  Dialog,
  EmptyState,
  ErrorState,
} from "@/components/ui/primitives";
import {
  useConnectSocialAccount,
  useDisconnectSocialAccount,
  useSocialAccounts,
} from "@/lib/queries/hooks";

const platforms: Array<{ id: ContentPlatform; name: string; description: string }> = [
  {
    id: "LinkedIn",
    name: "LinkedIn",
    description: "Authorize the workspace to connect a LinkedIn account.",
  },
  {
    id: "X",
    name: "X",
    description: "Authorize the workspace to connect an X account.",
  },
  {
    id: "Facebook",
    name: "Facebook",
    description: "Authorize the workspace to connect a Facebook Page.",
  },
];

function errorMessage(error: unknown): string {
  if (error instanceof ApiClientError) {
    return error.traceId ? `${error.message} Reference: ${error.traceId}` : error.message;
  }
  return error instanceof Error
    ? error.message
    : "The request could not be completed. Try again.";
}

function statusTone(status: string): "neutral" | "positive" | "warning" | "negative" {
  switch (status.toLowerCase()) {
    case "connected":
      return "positive";
    case "expired":
      return "warning";
    case "revoked":
    case "error":
      return "negative";
    default:
      return "neutral";
  }
}

function formatDate(value: string | null): string {
  if (!value) return "Not provided";
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? "Not provided"
    : new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(date);
}

function ConnectionsWorkspace({ workspaceId }: { workspaceId: string }) {
  const accounts = useSocialAccounts(workspaceId);
  const connect = useConnectSocialAccount(workspaceId);
  const disconnect = useDisconnectSocialAccount(workspaceId);
  const [selectedAccount, setSelectedAccount] = useState<SocialAccount | null>(null);

  return (
    <main className="ideas-page">
      <header className="ideas-page-heading">
        <div>
          <p className="eyebrow">WORKSPACE / DISTRIBUTION</p>
          <h1 className="mt-3 text-[clamp(34px,4.1vw,58px)] font-medium leading-[1.02] tracking-[-0.065em] text-[var(--text-1)]">
            Connected channels.
          </h1>
          <p className="ideas-page-intro">
            Review authorization state for the platforms supported by this workspace.
            Credentials stay on the server and are never shown here.
          </p>
        </div>
      </header>

      {connect.isError ? (
        <p className="ideas-page-error" role="alert">{errorMessage(connect.error)}</p>
      ) : null}
      {disconnect.isError ? (
        <p className="ideas-page-error" role="alert">{errorMessage(disconnect.error)}</p>
      ) : null}

      <section className="mt-8 grid gap-4 md:grid-cols-2" aria-labelledby="supported-platforms">
        <h2 id="supported-platforms" className="sr-only">Supported social platforms</h2>
        {platforms.map((platform) => (
          <article key={platform.id} className="platform-card">
            <div className="platform-card-body">
              <p className="eyebrow">SUPPORTED PLATFORM</p>
              <h3 className="platform-card-name">{platform.name}</h3>
              <p className="platform-card-description">{platform.description}</p>
            </div>
            <Button
              type="button"
              variant="secondary"
              busy={connect.isPending}
              disabled={connect.isPending}
              onClick={() => connect.mutate(platform.id, {
                onSuccess: (result) => window.location.assign(result.authorizationUrl),
              })}
            >
              Connect {platform.name}
            </Button>
          </article>
        ))}
      </section>

      <section className="mt-8" aria-labelledby="account-list-title">
        <div className="section-head">
          <div>
            <p className="eyebrow">AUTHORIZATION</p>
            <h2 id="account-list-title">Workspace accounts</h2>
          </div>
          {accounts.isSuccess ? (
            <span className="section-head-meta">{accounts.data.length} returned by the API</span>
          ) : null}
        </div>
        {accounts.isPending ? (
          <p className="py-7 text-sm text-[var(--text-3)]" role="status">Loading connected accounts…</p>
        ) : accounts.isError ? (
          <div className="py-6">
            <ErrorState
              title="Account status is unavailable"
              message={errorMessage(accounts.error)}
              onRetry={() => void accounts.refetch()}
            />
          </div>
        ) : accounts.data.length === 0 ? (
          <EmptyState
            title="No connected accounts"
            description="Connect LinkedIn or X to create a workspace authorization. Actual publishing availability depends on the backend worker and platform permissions."
          />
        ) : (
          <ul className="grid gap-3 mt-4 m-0 list-none p-0">
            {accounts.data.map((account) => (
              <li key={account.id} className="account-card">
                <div className="min-w-0">
                  <div className="account-card-headline">
                    <h3 className="account-card-name">
                      {account.displayName || account.username || account.platform}
                    </h3>
                    <Badge tone={statusTone(account.status)}>{account.status}</Badge>
                  </div>
                  <p className="account-card-handle">
                    {account.platform}{account.username ? ` · @${account.username.replace(/^@/, "")}` : ""}
                  </p>
                  {account.profileUrl ? (
                    <a
                      className="account-card-profile-link"
                      href={account.profileUrl}
                      target="_blank"
                      rel="noreferrer"
                    >
                      Open platform profile
                    </a>
                  ) : null}
                </div>
                <div className="account-card-meta">
                  <span>Connected {formatDate(account.connectedAt)}</span>
                  <span>Authorization expires {formatDate(account.tokenExpiresAt)}</span>
                </div>
                <div className="account-card-actions">
                  <Button type="button" variant="quiet" onClick={() => setSelectedAccount(account)}>
                    Disconnect
                  </Button>
                </div>
              </li>
            ))}
          </ul>
        )}
      </section>

      <p className="mt-8 pt-5 text-xs leading-5 text-[var(--text-3)] border-t border-[var(--border-1)]">
        Authorization and account metadata come from the workspace-scoped social API. This page does not expose tokens or claim that a platform is ready to publish unless the backend reports its account state.
      </p>

      <Dialog
        open={selectedAccount !== null}
        title="Disconnect social account?"
        onClose={() => setSelectedAccount(null)}
      >
        <p className="text-sm leading-6 text-[var(--text-2)]">
          {selectedAccount
            ? `This removes the stored authorization for ${selectedAccount.displayName || selectedAccount.username || selectedAccount.platform}.`
            : "This removes the stored workspace authorization."}
        </p>
        <div className="dialog-actions mt-5">
          <Button type="button" variant="quiet" onClick={() => setSelectedAccount(null)}>
            Keep connected
          </Button>
          <Button
            type="button"
            variant="danger"
            busy={disconnect.isPending}
            disabled={!selectedAccount || disconnect.isPending}
            onClick={() => {
              if (selectedAccount) {
                disconnect.mutate(selectedAccount.id, {
                  onSuccess: () => setSelectedAccount(null),
                });
              }
            }}
          >
            Disconnect
          </Button>
        </div>
      </Dialog>
    </main>
  );
}

export default function ConnectionsPage() {
  const { session } = useSession();
  const workspaceId = session?.workspaceId ?? "";
  return <ConnectionsWorkspace key={workspaceId} workspaceId={workspaceId} />;
}
