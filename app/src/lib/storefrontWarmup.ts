import { initialHealthChecks, runHealthChecks, type HealthCheck, type HealthConfig } from "./healthChecks";

/** Fisher-Yates shuffle into a new array, so each visit shows feature tips in a different order. */
export function shuffle<T>(items: readonly T[], random: () => number = Math.random): T[] {
  const result = [...items];
  for (let i = result.length - 1; i > 0; i--) {
    const j = Math.floor(random() * (i + 1));
    [result[i], result[j]] = [result[j], result[i]];
  }
  return result;
}

/** Returns a configured demo-site URL only when it is an absolute https URL. */
export function demoSiteUrl(value: string | undefined): string | null {
  try {
    const url = new URL(value?.trim() ?? "");
    return url.protocol === "https:" ? url.href : null;
  } catch {
    return null;
  }
}

export async function warmUpStorefront(
  config: HealthConfig,
  signal: AbortSignal,
  onChecks: (checks: HealthCheck[]) => void,
): Promise<void> {
  const controller = new AbortController();
  const abort = () => controller.abort();
  signal.addEventListener("abort", abort, { once: true });
  if (signal.aborted) abort();
  const deadline = setTimeout(abort, 180_000);

  try {
    while (!controller.signal.aborted) {
      const checks = initialHealthChecks().filter(check => check.required);
      onChecks(checks);
      await runHealthChecks(config, "quick", controller.signal, check => {
        const index = checks.findIndex(item => item.id === check.id);
        if (index < 0) return; // Optional capabilities do not gate startup.
        checks[index] = check;
        onChecks([...checks]);
      });
      if (controller.signal.aborted) break;
      if (checks.every(check => check.status === "healthy")) return;

      await new Promise<void>(resolve => {
        const finish = () => {
          clearTimeout(timer);
          controller.signal.removeEventListener("abort", finish);
          resolve();
        };
        const timer = setTimeout(finish, 5_000);
        controller.signal.addEventListener("abort", finish, { once: true });
        if (controller.signal.aborted) finish();
      });
    }
    if (signal.aborted) throw new DOMException("Storefront startup cancelled.", "AbortError");
    throw new Error("Storefront warm-up did not complete within 3 minutes.");
  } finally {
    clearTimeout(deadline);
    signal.removeEventListener("abort", abort);
  }
}
