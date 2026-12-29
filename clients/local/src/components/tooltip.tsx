import * as React from "react";
import * as TooltipPrimitive from "@radix-ui/react-tooltip";
import { useTranslation } from "react-i18next";
import { cn } from "@/lib/cn";

/** Long enough that a mouse on its way to something else opens nothing. */
const HOVER_DELAY_MS = 400;

type Described = { "aria-label"?: string; "aria-description"?: string };

/**
 * One short sentence on what a control does (CB-3473). It comes after a short hover and at once with keyboard focus, and
 * Escape closes it. A finger never sees it: what somebody needs to decide has to stand on the page or in the dialog too.
 *
 * `children` is one element that takes a ref and the props of a button. Without `text` it is drawn as it is. Give it no
 * `title` as well: the browser would show a second box.
 */
export function Tooltip({ text, children }: { text: string | null | undefined; children: React.ReactElement }) {
  if (!text) return children;
  // Read out as the control's description, open or not. An icon whose tooltip is only its name is not read twice.
  const child = children as React.ReactElement<Described>;
  const described = child.props["aria-label"] === text ? child : React.cloneElement(child, { "aria-description": text });
  return (
    <TooltipPrimitive.Provider delayDuration={HOVER_DELAY_MS} skipDelayDuration={0}>
      <TooltipPrimitive.Root>
        <TooltipPrimitive.Trigger
          asChild
          data-hint=""
          // Focus that comes back after a click (a dialog that closes) is not the keyboard's: no text over the page then.
          onFocus={(e) => {
            if (!e.currentTarget.matches(":focus-visible")) e.preventDefault();
          }}
        >
          {described}
        </TooltipPrimitive.Trigger>
        <TooltipPrimitive.Portal>
          <TooltipPrimitive.Content
            data-slot="tooltip"
            sideOffset={6}
            collisionPadding={8}
            className={cn(
              "z-[70] max-w-[min(18rem,calc(100vw-1rem))] rounded-md border border-[var(--color-border)] bg-popover px-2.5 py-1.5",
              "text-left text-xs font-normal leading-snug text-[var(--color-popover-foreground)] shadow-md [overflow-wrap:anywhere]",
            )}
          >
            {text}
          </TooltipPrimitive.Content>
        </TooltipPrimitive.Portal>
      </TooltipPrimitive.Root>
    </TooltipPrimitive.Provider>
  );
}

export type HintProps = {
  /** One short sentence on what happens when it is pressed. Never only the label again. */
  hint?: string | null;
  /** Why it can't be pressed now. Without it a disabled control says that the last press is still being worked on. */
  disabledHint?: string | null;
};

/** The text to show for a control: what it does, or why it can't be used now. */
export function useHintText({ hint, disabledHint }: HintProps, disabled: boolean | undefined): string | null {
  const { t } = useTranslation();
  if (!hint) return null;
  return disabled ? (disabledHint ?? t("hint.busy")) : hint;
}

/**
 * What a disabled control with a hint gets in place of `disabled`: the mouse and the keyboard still reach it, so that the
 * reason can be read, and a press does nothing (a submit button sends no form either).
 */
export const inertProps = {
  "aria-disabled": true,
  onClick: (e: React.MouseEvent) => {
    e.preventDefault();
    e.stopPropagation();
  },
} as const;

/** A plain `<button>` with a hint, for the places that draw their own. The Button component has the same two props. */
export const HintButton = React.forwardRef<HTMLButtonElement, React.ButtonHTMLAttributes<HTMLButtonElement> & HintProps>(
  ({ hint, disabledHint, disabled, className, ...props }, ref) => {
    const text = useHintText({ hint, disabledHint }, disabled);
    return (
      <Tooltip text={text}>
        <button
          ref={ref}
          className={cn("aria-disabled:cursor-not-allowed aria-disabled:opacity-50", className)}
          {...props}
          {...(disabled && text ? inertProps : { disabled })}
        />
      </Tooltip>
    );
  },
);
HintButton.displayName = "HintButton";
