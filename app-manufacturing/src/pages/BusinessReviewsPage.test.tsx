import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Review } from "@/services/businessReviews";
import BusinessReviewsPage from "./BusinessReviewsPage";

const access = vi.hoisted(() => ({ allowed: true }));
vi.mock("@/context/AuthContext", () => ({ useAuth: () => ({ user: { id: "4", appRole: "manufacturing-engineer" } }) }));
vi.mock("@/services/dabAuth", () => ({ canReviewCollaboration: () => access.allowed }));

const item: Review = {
  id: "case-3", objective: "Review capacity", origin: "Executive", revision: 12,
  from: "2026-04-01", to: "2026-06-30", status: "AwaitingDecision", expiresAt: "2099-05-01T00:00:00Z",
  departments: ["Finance", "Manufacturing"], limitations: [],
  tasks: [
    { department: "Finance", status: "AwaitingDecision", recommendation: "Finance only" },
    { department: "Manufacturing", status: "AwaitingDecision", recommendation: "Adjust shifts" },
  ],
};

function setup(items: Review[] = [item]) {
  const post = vi.fn(async (_url: string, _body: unknown) => new Response(null, { status: 204 }));
  vi.stubGlobal("fetch", vi.fn(async (url: string, init: RequestInit) => init.method === "POST"
    ? post(url, JSON.parse(init.body as string))
    : Response.json({ actor: "Manufacturing", items, policies: [] })));
  render(<QueryClientProvider client={new QueryClient()}><BusinessReviewsPage /></QueryClientProvider>);
  return post;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  access.allowed = true;
});

describe("Peter's review inbox", () => {
  it("does not request review data without the collaboration scope", () => {
    access.allowed = false;
    setup();
    expect(screen.getByRole("alert")).toHaveTextContent("access required");
    expect(fetch).not.toHaveBeenCalled();
  });

  it("sends only Peter's decision for the displayed revision and hides other proposals", async () => {
    const post = setup();
    expect(screen.getByRole("status", { name: "Loading business reviews" })).toBeInTheDocument();
    expect(await screen.findByText("Adjust shifts")).toBeInTheDocument();
    expect(screen.queryByText("Finance only")).toBeNull();
    expect(screen.queryByText("Authorize")).toBeNull();
    fireEvent.click(screen.getByText("Reject"));
    await screen.findByText("Review change saved.");
    expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/api\/business-reviews\/case-3\/decision$/),
      { revision: 12, action: "reject", department: "Manufacturing" });
  });

  it("does not offer decisions after expiry", async () => {
    setup([{ ...item, expiresAt: "2020-01-01T00:00:00Z" }]);
    await screen.findByText("Review capacity");
    expect(screen.queryByText("Accept")).toBeNull();
    expect(screen.queryByText("Reject")).toBeNull();
  });

  it("authorizes its own consultation and displays server conflicts", async () => {
    const post = setup([{ ...item, origin: "Manufacturing", status: "AwaitingApproval", departments: ["People"], tasks: [] }]);
    post.mockResolvedValueOnce(Response.json({ error: "Decision expired." }, { status: 409 }));
    fireEvent.click(await screen.findByText("Authorize"));
    expect(await screen.findByRole("alert")).toHaveTextContent("Decision expired.");
    expect(post).toHaveBeenCalledWith(expect.any(String), { revision: 12, action: "authorize" });
  });

  it("requests a single department and edits only Manufacturing receiver policy", async () => {
    const post = setup([]);
    const ask = await screen.findByLabelText("Ask");
    expect(within(ask).queryByText("Manufacturing")).toBeNull();
    fireEvent.change(ask, { target: { value: "Finance" } });
    fireEvent.change(screen.getByLabelText("From"), { target: { value: item.from } });
    fireEvent.change(screen.getByLabelText("To"), { target: { value: item.to } });
    fireEvent.click(screen.getByText("Request review"));
    await screen.findByText("Review change saved.");
    expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/business-reviews$/), {
      objective: expect.stringContaining("urgent purchases"), departments: ["Finance"], from: item.from, to: item.to,
    });
    const policy = within(screen.getByRole("form", { name: "Policy for People" }));
    expect(policy.getByRole("checkbox")).toBeChecked();
    expect(policy.getByRole("combobox")).toHaveValue("ManualOnly");
    fireEvent.click(policy.getByRole("checkbox"));
    fireEvent.click(policy.getByText("Save policy"));
    await waitFor(() => expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/policy$/), {
      source: "People", target: "Manufacturing", mode: "ManualOnly", requireApproval: false,
    }));
  });
});
