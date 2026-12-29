// CB-421: one focus and keyboard contract for every modal the console opens. A dialog takes the
// focus when it opens, keeps Tab inside it, closes on Escape and gives the focus back to whatever
// opened it. That is what WCAG 2.2 expects of a modal (2.1.2 No Keyboard Trap, 2.4.3 Focus Order).

import { useEffect, useRef } from "react";

// A dialog can open another (the agent drawer asks before a disruptive action). Only the top one
// handles Escape and Tab, so Escape closes the question, not the drawer behind it.
const dialogStack: HTMLElement[] = [];

const FOCUSABLE = [
  "a[href]",
  "button:not([disabled])",
  "input:not([disabled])",
  "select:not([disabled])",
  "textarea:not([disabled])",
  '[tabindex]:not([tabindex="-1"])',
].join(",");

function focusable(container: HTMLElement | null): HTMLElement[] {
  if (!container) return [];
  return Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE)).filter(
    (el) => el.getAttribute("aria-hidden") !== "true" && el.offsetParent !== null,
  );
}

export function useDialog<T extends HTMLElement = HTMLDivElement>(onClose: () => void) {
  const ref = useRef<T>(null);
  const closeRef = useRef(onClose);
  closeRef.current = onClose;

  useEffect(() => {
    const container = ref.current;
    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    if (container) dialogStack.push(container);
    const first = container?.querySelector<HTMLElement>("[data-autofocus]") ?? focusable(container)[0] ?? container;
    first?.focus();

    const onKeyDown = (event: KeyboardEvent) => {
      if (!container || dialogStack[dialogStack.length - 1] !== container) return;
      if (event.key === "Escape") {
        // CB-3475: the first Escape closes the text of a button, which the tooltip does itself; the next one the dialog.
        if (document.querySelector('[data-slot="tooltip"]')) return;
        event.preventDefault();
        event.stopPropagation();
        closeRef.current();
        return;
      }
      if (event.key !== "Tab" || !container) return;
      const items = focusable(container);
      if (items.length === 0) {
        event.preventDefault();
        container.focus();
        return;
      }
      const firstItem = items[0];
      const lastItem = items[items.length - 1];
      if (event.shiftKey && (document.activeElement === firstItem || document.activeElement === container)) {
        event.preventDefault();
        lastItem.focus();
      } else if (!event.shiftKey && document.activeElement === lastItem) {
        event.preventDefault();
        firstItem.focus();
      }
    };

    document.addEventListener("keydown", onKeyDown, true);
    return () => {
      document.removeEventListener("keydown", onKeyDown, true);
      if (container) {
        const index = dialogStack.lastIndexOf(container);
        if (index >= 0) dialogStack.splice(index, 1);
      }
      if (previous?.isConnected) previous.focus();
    };
  }, []);

  return ref;
}