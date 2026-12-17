import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import { personaForRole } from "@/lib/personas";
import type { Review, ReviewInbox } from "@/services/businessReviews";
import BusinessReviewsPage from "./BusinessReviewsPage";

const auth = vi.hoisted(() => ({ user: { id: "1", appRole: "executive-admin" } }));
vi.mock("@/context/AuthContext", () => ({ useAuth: () => auth }));
vi.mock("@/hooks/useCan", () => ({
  useScopeChecker: () => (scope: string) => personaForRole(auth.user.appRole)?.scopes.includes(scope),
}));
vi.mock("@/components/AdminHeader", () => ({ default: () => null }));
vi.mock("@/components/Footer", () => ({ default: () => null }));

const review: Review = {
  id: "case-1", revision: 7, status: "Partial", from: "2026-01-01", to: "2026-03-31",
  createdAt: "2026-04-01T00:00:00Z", expiresAt: "2099-01-01T00:00:00Z",
  origin: "Executive", departments: ["People", "Finance"], objective: "Workforce impact",
  report: "Restricted report", plan: "Reconcile staffing evidence", limitations: ["Missing cost data"], memoryUsed: ["L1"],
  tasks: [
    { department: "Finance", status: "AwaitingDecision", traceId: "trace-12", recommendation: "Finance proposal",
      costs: [{ component: "Freight", amountUsd: 12.5, evidenceId: "ev-1" }] },
    { department: "People", status: "AwaitingConsent", summary: "Staffing evidence" },
  ],
};

function setup(view: "reviews" | "advisor" | "recommendations" | "memory" | "collaboration", actor: ReviewInbox["actor"],
  item: Review | Review[] = review) {
  const data: ReviewInbox = {
    actor, items: Array.isArray(item) ? item : [item], policies: [], lessonOptions: ["Verify coverage before hiring."],
    lessons: [{ id: "L1", reviewId: "previous", status: "Approved", expiresAt: review.expiresAt, text: "Approved lesson" }],
  };
  const post = vi.fn(async (_path: string, _body: unknown) => new Response(null, { status: 204 }));
  vi.stubGlobal("fetch", vi.fn(async (path: string, options: RequestInit) =>
    options.method === "POST" ? post(path, JSON.parse(options.body as string)) : Response.json(data)));
  const client = new QueryClient();
  const page = () => (
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[`/executive/${view}${view === "advisor" ? "?parent=case-1" : ""}`]}>
        <BusinessReviewsPage view={view} />
      </MemoryRouter>
    </QueryClientProvider>
  );
  const result = render(page());
  return { data, post, rerender: () => result.rerender(page()) };
}

afterEach(() => {
  auth.user = { id: "1", appRole: "executive-admin" };
  vi.unstubAllGlobals();
});

describe("business reviews", () => {
  it("shows partial evidence and sends one revision-bound endorsement even on repeated clicks", async () => {
    const { post } = setup("reviews", "Executive");
    expect(screen.getByRole("status", { name: "Loading business reviews" })).toBeInTheDocument();
    expect(await screen.findByText("Missing cost data")).toBeInTheDocument();
    expect(screen.getByText("Lesson L1 · Source previous · Approved")).toBeInTheDocument();
    expect(screen.getByText("Reconcile staffing evidence")).toBeInTheDocument();
    expect(screen.getByText("Freight · $12.50 · Evidence ev-1")).toBeInTheDocument();
    expect(screen.queryByText("Simulate 5% cost sensitivity")).toBeNull();
    expect(screen.getByRole("figure")).toHaveTextContent("Awaiting Consent");
    expect(screen.queryByText("Accept")).toBeNull();
    fireEvent.change(screen.getByRole("spinbutton"), { target: { value: "250" } });
    const button = screen.getByText("Endorse recommendations");
    fireEvent.click(button);
    fireEvent.click(button);
    await screen.findByText("Review change saved.");
    expect(post).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/api\/business-reviews\/case-1\/decision$/),
      { action: "endorse", revision: 7, amountUsd: 250 });
  });

  it("runs only a revision-bound local sensitivity and keeps hypothetical results out of outcomes", async () => {
    const { post, data } = setup("reviews", "Executive", { ...review, status: "Ready" });
    const simulate = await screen.findByText("Simulate 5% cost sensitivity");
    data.items[0].simulatedUsd = 100;
    fireEvent.click(simulate);
    expect(await screen.findByText(/Hypothetical 5% cost sensitivity: \$100.00/)).toBeInTheDocument();
    expect(post).toHaveBeenCalledWith(expect.stringMatching(/case-1\/decision$/), { action: "simulate", revision: 7 });
    expect(screen.queryByText("Simulate 5% cost sensitivity")).toBeNull();
    expect(screen.getByText("Measured outcome").parentElement).toHaveTextContent("Not recorded");
  });

  it.each(["Ready", "Completed"])("does not expose executive actions on a %s department case", async status => {
    setup("reviews", "Executive", { ...review, origin: "People", status });
    await screen.findByText("Workforce impact");
    for (const label of ["Simulate 5% cost sensitivity", "Endorse recommendations", "Record outcome", "Ask a follow-up"]) {
      expect(screen.queryByText(label)).toBeNull();
    }
  });

  it("keeps linked follow-ups within their original scope and reporting period", async () => {
    const { post } = setup("advisor", "Executive");
    const question = await screen.findByLabelText("Objective");
    expect(screen.queryByLabelText("Manufacturing")).toBeNull();
    fireEvent.change(question, { target: { value: "Which costs are missing?" } });
    fireEvent.click(screen.getByLabelText("Finance"));
    fireEvent.click(screen.getByText("Request follow-up"));
    await waitFor(() => expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/business-reviews$/), {
      objective: "Which costs are missing?", parentId: "case-1", from: review.from, to: review.to, departments: ["People"],
    }));
  });

  it("shows an unmeasured estimate and submits zero as a measured outcome", async () => {
    const { post } = setup("recommendations", "Executive", {
      ...review, status: "Completed", estimatedUsd: 42, tasks: [{ ...review.tasks[0], status: "Accepted" }],
    });
    expect(await screen.findByText("$42.00")).toBeInTheDocument();
    expect(screen.getByText("Not comparable")).toBeInTheDocument();
    fireEvent.change(screen.getByRole("spinbutton"), { target: { value: "0" } });
    fireEvent.click(screen.getByText("Record outcome"));
    await waitFor(() => expect(post).toHaveBeenCalledWith(expect.any(String), { action: "measure", revision: 7, amountUsd: 0 }));
  });

  it("offers curated memory only and forgets a lesson by its source", async () => {
    const completed = { ...review, status: "Completed", tasks: [{ ...review.tasks[0], status: "Accepted" }] };
    const { post } = setup("memory", "Executive", [
      completed, { ...completed, id: "previous" }, { ...completed, id: "department", origin: "Finance" },
      { ...completed, id: "unverified", tasks: review.tasks }, { ...completed, id: "missing-costs", tasks: [{ ...completed.tasks[0], costs: [] }] },
    ]);
    const reviewField = await screen.findByLabelText("Supporting review");
    expect(within(reviewField).getAllByRole("option").map(option => (option as HTMLOptionElement).value)).toEqual(["", "case-1"]);
    expect(screen.queryByRole("textbox")).toBeNull();
    fireEvent.change(reviewField, { target: { value: "case-1" } });
    fireEvent.change(screen.getByLabelText("Curated lesson"), { target: { value: "Verify coverage before hiring." } });
    fireEvent.click(screen.getByText("Approve lesson"));
    await screen.findByText("Review change saved.");
    expect(post).toHaveBeenCalledWith(expect.stringMatching(/case-1\/memory$/), { action: "approve", text: "Verify coverage before hiring." });
    fireEvent.click(screen.getByText("Forget lesson"));
    await waitFor(() => expect(post).toHaveBeenCalledWith(expect.stringMatching(/previous\/memory$/), { action: "forget", lessonId: "L1" }));
  });

  it("replaces executive content with a diagnostics allowlist on a role switch", async () => {
    const { data, rerender } = setup("collaboration", "Executive");
    expect(await screen.findByText("Restricted report")).toBeInTheDocument();
    auth.user = { id: "2", appRole: "it-admin" };
    data.actor = "Diagnostics";
    rerender();
    expect(screen.queryByText("Restricted report")).toBeNull();
    expect(await screen.findByText("trace-12")).toBeInTheDocument();
    fireEvent(window, new CustomEvent("webpubsub", { detail: { group: "business-reviews", event: "Confidential payload" } }));
    expect(screen.getByRole("status")).not.toHaveTextContent("None observed");
    expect(screen.queryByText(/Confidential payload/)).toBeNull();
    for (const text of ["Restricted report", "Workforce impact", "Finance proposal", "Staffing evidence", "Approved lesson", "Reconcile staffing evidence"]) {
      expect(screen.queryByText(text)).toBeNull();
    }
    expect(screen.queryByRole("button")).toBeNull();
  });

  it.each([["finance-admin", "Finance"], ["hr-admin", "People"]] as const)(
    "limits %s to its own task, decisions and receiver policy", async (appRole, actor) => {
      auth.user.appRole = appRole;
      const { post } = setup("collaboration", actor);
      post.mockResolvedValueOnce(Response.json({ error: "The revision changed." }, { status: 409 }));
      fireEvent.click(await screen.findByText("Accept"));
      expect(await screen.findByRole("alert")).toHaveTextContent("The revision changed.");
      expect(post).toHaveBeenCalledWith(expect.any(String), { action: "accept", revision: 7, department: actor });
      expect(screen.queryByText("Endorse recommendations")).toBeNull();
      const policy = within(screen.getByRole("form", { name: "Policy for Manufacturing" }));
      expect(policy.getByRole("checkbox")).toBeChecked();
      expect(policy.getByRole("combobox")).toHaveValue("ManualOnly");
      fireEvent.change(policy.getByRole("combobox"), { target: { value: "Disabled" } });
      fireEvent.click(policy.getByText("Save policy"));
      await waitFor(() => expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/policy$/),
        { source: "Manufacturing", target: actor, mode: "Disabled", requireApproval: true }));
    });
});
