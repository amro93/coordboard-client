// CB-415: the console's light/dark theme. The choice is kept per browser; with no choice the
// operating system's preference is used. The `dark` class and the colour-scheme switch drive
// both the Tailwind tokens (styles/globals.css) and native form controls.

export type Theme = "light" | "dark";

const STORAGE_KEY = "coordboard.console.theme";

export function storedTheme(): Theme | null {
  try {
    const value = window.localStorage.getItem(STORAGE_KEY);
    return value === "light" || value === "dark" ? value : null;
  } catch {
    return null;
  }
}

export function systemTheme(): Theme {
  return window.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light";
}

export function currentTheme(): Theme {
  return storedTheme() ?? systemTheme();
}

export function applyTheme(theme: Theme) {
  const root = document.documentElement;
  root.classList.toggle("dark", theme === "dark");
  root.style.colorScheme = theme;
  root.dataset.theme = theme;
}

/** Applies the saved (or system) theme before React renders, so the first paint is in the right theme. */
export function initTheme(): Theme {
  const theme = currentTheme();
  applyTheme(theme);
  return theme;
}

export function saveTheme(theme: Theme) {
  try {
    window.localStorage.setItem(STORAGE_KEY, theme);
  } catch {
    // private mode: the theme still applies for this page
  }
  applyTheme(theme);
}