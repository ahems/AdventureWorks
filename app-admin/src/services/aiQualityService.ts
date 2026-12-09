import { z } from "zod";
import { getFunctionsApiUrl } from "@/lib/utils";
import { getFunctionsAccessToken, getTabAuthorizationGeneration, isTabAuthorizationGenerationCurrent } from "./dabAuth";

const count = z.number().int().nonnegative();
const runSchema = z.object({
  evalId: z.string(), runId: z.string(), evalName: z.string(), runName: z.string().nullable(),
  kind: z.string(), target: z.string(), gitSha: z.string().nullable(), status: z.string(),
  createdAt: z.string().nullable(), passed: count, failed: count, errored: count, total: count,
  criteria: z.array(z.object({ name: z.string(), passed: count, failed: count })).max(30),
  reportUrl: z.string().url().nullable(),
});
const listSchema = z.object({
  status: z.enum(["available", "no-data", "unavailable", "forbidden", "throttled"]),
  asOf: z.string(), runs: z.array(runSchema).max(50), reason: z.string().nullable(),
});
const detailSchema = z.object({
  run: runSchema,
  items: z.array(z.object({
    id: z.string(), status: z.string(),
    results: z.array(z.object({
      name: z.string(), score: z.number().nullable(), passed: z.boolean().nullable(), label: z.string().nullable(),
    })).max(30),
  })).max(100),
  truncated: z.boolean(),
});

export type AiQualityRun = z.infer<typeof runSchema>;
export type AiQualityRunList = z.infer<typeof listSchema>;
export type AiQualityRunDetail = z.infer<typeof detailSchema>;

export class AiQualityError extends Error {
  constructor(public status: number) {
    super(status === 401 || status === 403 ? "AI quality access denied." :
      status === 404 ? "Evaluation run not found." : "AI quality results are unavailable.");
  }
}

const ID = /^[A-Za-z0-9_-]{1,128}$/;

async function request<T>(path: string, schema: z.ZodType<T>, signal?: AbortSignal): Promise<T> {
  const generation = getTabAuthorizationGeneration();
  const ensureSession = () => {
    if (!isTabAuthorizationGenerationCurrent(generation)) throw new Error("The admin session has changed.");
  };
  const token = await getFunctionsAccessToken();
  ensureSession();
  if (!token) throw new AiQualityError(401);
  const response = await fetch(`${getFunctionsApiUrl().replace(/\/$/, "")}/api/ai-quality${path}`, {
    signal, headers: { Authorization: `Bearer ${token}` },
  });
  ensureSession();
  if (!response.ok) throw new AiQualityError(response.status);
  const parsed = schema.safeParse(await response.json().catch(() => undefined));
  if (!parsed.success) throw new Error("The AI quality response has an unsupported format.");
  return parsed.data;
}

export const aiQualityService = {
  runs: (signal?: AbortSignal) => request("/runs", listSchema, signal),
  run: (evalId: string, runId: string, signal?: AbortSignal) => {
    if (!ID.test(evalId) || !ID.test(runId)) throw new Error("Invalid evaluation or run ID.");
    return request(`/evals/${encodeURIComponent(evalId)}/runs/${encodeURIComponent(runId)}`, detailSchema, signal);
  },
};

/** Pass rate (0–1) over scored rows; null when nothing was scored. */
export function passRate(passed: number, failed: number): number | null {
  const scored = passed + failed;
  return scored === 0 ? null : passed / scored;
}
