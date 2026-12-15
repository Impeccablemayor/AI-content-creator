"use client";

import { useEffect, useState, useCallback } from "react";
import { useRouter } from "next/navigation";
import {
  CommandDialog,
  CommandInput,
  CommandList,
  CommandEmpty,
  CommandGroup,
  CommandItem,
  CommandSeparator,
} from "@/components/ui/command";
import { useTheme } from "@/components/theme/theme-provider";

type NavItem = { label: string; href: string; hint?: string };

const navigation: NavItem[] = [
  { label: "Home", href: "/", hint: "Workspace overview" },
  { label: "Strategy", href: "/strategy", hint: "Brand, audience, direction" },
  { label: "Ideas", href: "/content/ideas", hint: "Review opportunities" },
  { label: "Drafts", href: "/content/drafts", hint: "Write and approve" },
  { label: "Publishing", href: "/content/calendar", hint: "Schedule and status" },
  { label: "Analytics", href: "/analytics", hint: "Post-level metrics" },
  { label: "AI insights", href: "/ai-insights", hint: "Model outputs" },
  { label: "Connections", href: "/connections", hint: "Platform accounts" },
  { label: "Settings", href: "/settings", hint: "Workspace settings" },
];

export function openCommandPalette(): void {
  window.dispatchEvent(new Event("mayorx:command-palette:open"));
}

export function CommandPalette() {
  const router = useRouter();
  const { theme, toggleTheme } = useTheme();
  const [open, setOpen] = useState(false);

  useEffect(() => {
    function onKey(event: KeyboardEvent) {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setOpen((previous) => !previous);
      }
    }
    function onOpen() {
      setOpen(true);
    }
    window.addEventListener("keydown", onKey);
    window.addEventListener("mayorx:command-palette:open", onOpen);
    return () => {
      window.removeEventListener("keydown", onKey);
      window.removeEventListener("mayorx:command-palette:open", onOpen);
    };
  }, []);

  const run = useCallback(
    (action: () => void) => {
      setOpen(false);
      action();
    },
    [],
  );

  return (
    <CommandDialog open={open} onOpenChange={setOpen} title="Command menu" description="Jump to a workspace or run an action">
      <CommandInput placeholder="Type a route or action…" />
      <CommandList>
        <CommandEmpty>No matches</CommandEmpty>
        <CommandGroup heading="Navigate">
          {navigation.map((item) => (
            <CommandItem
              key={item.href}
              value={`${item.label} ${item.hint ?? ""}`}
              onSelect={() => run(() => router.push(item.href))}
            >
              <span className="cmdk-item-primary">{item.label}</span>
              {item.hint ? <span className="cmdk-item-hint">{item.hint}</span> : null}
            </CommandItem>
          ))}
        </CommandGroup>
        <CommandSeparator />
        <CommandGroup heading="Actions">
          <CommandItem value="toggle theme dark light" onSelect={() => run(toggleTheme)}>
            <span className="cmdk-item-primary">Toggle theme</span>
            <span className="cmdk-item-hint">Currently {theme}</span>
          </CommandItem>
          <CommandItem value="new draft content idea" onSelect={() => run(() => router.push("/content/ideas"))}>
            <span className="cmdk-item-primary">Review ideas</span>
            <span className="cmdk-item-hint">Open the ideas workspace</span>
          </CommandItem>
          <CommandItem value="schedule post publishing" onSelect={() => run(() => router.push("/content/calendar"))}>
            <span className="cmdk-item-primary">Open publishing queue</span>
            <span className="cmdk-item-hint">Scheduled and recent posts</span>
          </CommandItem>
        </CommandGroup>
      </CommandList>
      <div className="cmdk-footer">
        <span className="cmdk-footer-group">
          <kbd className="cmdk-kbd">↑</kbd>
          <kbd className="cmdk-kbd">↓</kbd>
          <span>navigate</span>
        </span>
        <span className="cmdk-footer-group">
          <kbd className="cmdk-kbd">↵</kbd>
          <span>select</span>
        </span>
        <span className="cmdk-footer-group">
          <kbd className="cmdk-kbd">esc</kbd>
          <span>close</span>
        </span>
      </div>
    </CommandDialog>
  );
}
