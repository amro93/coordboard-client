import { useEffect, useState } from "react";

/** CB-3131: the page reads the client's state every 5 s; three polls without an answer and the last one no longer counts. */
export const ANSWER_LIMIT_MS = 15_000;

/**
 * CB-3131: whether the client still answers. False once a read failed after the last good answer, or when that answer
 * is older than the limit (a read that hangs never fails). One slow answer inside the limit changes nothing. The times
 * are the query's own; the error itself is no use here, a new read clears it while there is no data yet.
 */
export function useAnswering(lastGoodAt: number, lastFailedAt: number): boolean {
  const [lateAfter, setLateAfter] = useState<number | null>(null);

  useEffect(() => {
    let timer: number | undefined;
    // A hidden page does not read, so its answer gets old without a fault: the limit runs only while it is visible.
    const arm = () => {
      window.clearTimeout(timer);
      if (document.visibilityState === "visible") timer = window.setTimeout(() => setLateAfter(lastGoodAt), ANSWER_LIMIT_MS);
    };
    arm();
    document.addEventListener("visibilitychange", arm);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener("visibilitychange", arm);
    };
  }, [lastGoodAt]);

  return lastFailedAt <= lastGoodAt && lateAfter !== lastGoodAt;
}
