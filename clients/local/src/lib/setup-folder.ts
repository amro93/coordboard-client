import type { FolderSource, SetupInfo } from "@/api/local";

/** CB-1450: what the person chose and typed; each way keeps its own text when they look at another one. */
export type FolderChoice = { source: FolderSource; created: string; chosen: string; url: string; copied: string };

export function firstFolderChoice(setup: SetupInfo): FolderChoice {
  return { source: "create", created: setup.defaultFolder, chosen: "", url: "", copied: "" };
}

/** Documents/coordboard/<name of the project in the web address>; the suggested folder while there is no name yet. */
export function copyFolder(setup: SetupInfo, url: string): string {
  const name = (/[/:]([^/:]+?)(?:\.git)?\/*$/.exec(url.trim())?.[1] ?? "").replace(/[^\w.-]/g, "-").replace(/^\.+/, "");
  if (!setup.folderRoot || !name || !/[/:][^/:]+[/:]/.test(url)) return setup.defaultFolder;
  return `${setup.folderRoot}${setup.folderRoot.includes("\\") ? "\\" : "/"}${name}`;
}

/** The folder and web address to send, or null while something is still missing. */
export function folderRequest(setup: SetupInfo, choice: FolderChoice): { source: FolderSource; folder: string; cloneUrl?: string } | null {
  const url = choice.url.trim();
  const folder = (choice.source === "create" ? choice.created : choice.source === "choose" ? choice.chosen : choice.copied || copyFolder(setup, url)).trim();
  if (!folder || (choice.source === "clone" && !url)) return null;
  return { source: choice.source, folder, ...(choice.source === "clone" ? { cloneUrl: url } : {}) };
}
