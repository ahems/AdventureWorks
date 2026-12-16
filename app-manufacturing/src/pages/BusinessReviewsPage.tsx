import { useEffect, useRef, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { DetailPageSkeleton } from "@/components/LoadingSkeletons";
import { useAuth } from "@/context/AuthContext";
import { canReviewCollaboration } from "@/services/dabAuth";
import { getInbox, postReview, type Policy, type Review, type Submit, type Target } from "@/services/businessReviews";

const prompts = {
  People: "Assess staffing and shift coverage for the production plan.",
  Finance: "Assess funding and cash impact for urgent purchases.",
};
const senders = ["Executive", "Finance", "People"] as const;

export default function BusinessReviewsPage() {
  const { user } = useAuth();
  if (user?.appRole !== "manufacturing-engineer" || !canReviewCollaboration()) {
    return <p role="alert">Manufacturing collaboration access required.</p>;
  }
  return <Workspace key={user.id} userId={user.id} />;
}

function Workspace({ userId }: { userId: string }) {
  const client = useQueryClient();
  const key = ["business-reviews", userId, "Manufacturing"];
  const query = useQuery({
    queryKey: key, queryFn: ({ signal }) => getInbox(signal), retry: false, gcTime: 0,
  });
  const busy = useRef(false);
  const mutation = useMutation({
    mutationFn: postReview,
    onSettled: async () => {
      await client.invalidateQueries({ queryKey: key });
      busy.current = false;
    },
  });
  const submit: Submit = (command, onSuccess) => {
    if (busy.current) return;
    busy.current = true;
    mutation.mutate(command, { onSuccess });
  };
  if (query.isLoading) return <div role="status" aria-label="Loading business reviews"><DetailPageSkeleton /></div>;
  const data = query.data;
  if (query.error || data?.actor !== "Manufacturing") return <p role="alert">Manufacturing reviews unavailable for this session.</p>;
  const items = data.items.filter(item => item.origin === "Manufacturing" || item.departments.includes("Manufacturing"));
  return (
    <div className="container mx-auto space-y-4 px-4 py-6 font-doodle text-doodle-text">
      <h1 className="text-3xl font-bold">Business Reviews</h1>
      <p>Manufacturing decision inbox · Decisions apply to the specified revision only. They do not approve tools, purchases or production changes.</p>
      {mutation.error && <p role="alert" className="text-doodle-accent">{mutation.error.message}</p>}
      <p role="status">{mutation.isPending ? "Saving…" : mutation.isSuccess ? "Review change saved." : null}</p>
      <fieldset disabled={mutation.isPending} className="space-y-5 min-w-0">
        {!items.length && <p>No assigned or requested reviews.</p>}
        {items.map(item => <ReviewCard key={`${item.id}:${item.revision}`} review={item} submit={submit} />)}
        <div className="grid lg:grid-cols-2 gap-5">
          <Consultation submit={submit} />
          <section className="doodle-card p-4 space-y-3">
            <h2 className="text-xl font-bold">Incoming requests to Manufacturing</h2>
            <p>Only new review requests are affected. Existing hand-offs are unchanged.</p>
            {senders.map(source => {
              const policy = data.policies.find(row => row.target === "Manufacturing" && row.source === source)
                ?? { source, target: "Manufacturing", mode: "ManualOnly", requireApproval: true };
              return <PolicyForm key={`${source}:${policy.mode}:${policy.requireApproval}`} policy={policy} submit={submit} />;
            })}
          </section>
        </div>
      </fieldset>
    </div>
  );
}

function ReviewCard({ review, submit }: { review: Review; submit: Submit }) {
  const { revision, origin, status, tasks, expiresAt } = review;
  const owner = origin === "Manufacturing";
  const task = tasks.find(item => item.department === "Manufacturing");
  const [expired, setExpired] = useState(false);
  useEffect(() => {
    const delay = Date.parse(expiresAt) - Date.now();
    if (!(delay > 0 && delay < 2_147_483_647)) return;
    const timer = setTimeout(() => setExpired(true), delay + 1);
    return () => clearTimeout(timer);
  }, [expiresAt]);
  const open = !expired && Date.parse(expiresAt) > Date.now() &&
    !["Completed", "Expired", "Cancelled", "Declined", "Rejected", "Failed"].includes(status);
  const path = `/${encodeURIComponent(review.id)}/decision` as const;
  const consent = task?.status === "AwaitingConsent";
  return (
    <article className="doodle-card p-5 space-y-3 break-words">
      <header>
        <p>{origin} → {review.departments.join(", ")} · {status}</p>
        <h2 className="text-xl font-bold">{review.objective}</h2>
        <p>{review.from} – {review.to} · {review.id} · Revision {revision}</p>
        <p>Decision deadline {new Date(expiresAt).toLocaleString()}</p>
      </header>
      {task && <p>Manufacturing · {task.status}</p>}
      {task?.summary && <p>{task.summary}</p>}
      {task?.recommendation && <p><strong>Recommendation:</strong> {task.recommendation}</p>}
      {review.limitations?.map((text, i) => <p key={i}>Limitation: {text}</p>)}
      {owner && review.report && <p className="whitespace-pre-wrap">{review.report}</p>}
      {owner && status === "Completed" && (review.escalated ? <strong>Referred for executive review</strong> :
        <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "escalate" } })}>
          Refer to Executive Advisor
        </button>)}
      {open && owner && status === "AwaitingApproval" && <>
        <p>Continuation · Authorize this read-only consultation or decline to stop before dispatch.</p>
        <div className="flex gap-2">
          <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "authorize" } })}>Authorize</button>
          <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "decline" } })}>Decline</button>
        </div>
      </>}
      {open && owner && <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "cancel" } })}>Cancel review</button>}
      {open && (consent || task?.status === "AwaitingDecision") && <>
        <p>{consent
          ? "Delegation consent · Reject to withhold Manufacturing participation in this consultation."
          : "Business proposal · Reject to decline, or accept for separate operational review. No automatic execution."}</p>
        <div className="flex gap-2">
          <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "accept", department: "Manufacturing" } })}>Accept</button>
          <button className="doodle-button" onClick={() => submit({ path, body: { revision, action: "reject", department: "Manufacturing" } })}>Reject</button>
        </div>
      </>}
    </article>
  );
}

function Consultation({ submit }: { submit: Submit }) {
  const [target, setTarget] = useState<Target>("People");
  const [objective, setObjective] = useState(prompts[target]);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  return (
    <form className="doodle-card p-4 space-y-3" onSubmit={event => {
      event.preventDefault();
      submit({ path: "", body: { objective: objective.trim(), departments: [target], from, to } }, () => setObjective(""));
    }}>
      <h2 className="text-xl font-bold">Request a consultation</h2>
      <label className="block">Ask
        <select className="doodle-input ml-2" value={target} onChange={event => {
          const department = event.target.value as Target;
          setTarget(department);
          setObjective(prompts[department]);
        }}>
          {Object.keys(prompts).map(item => <option key={item}>{item}</option>)}
        </select>
      </label>
      <label className="block">Aggregate question only — no private records
        <textarea className="doodle-input block w-full" required value={objective} onChange={e => setObjective(e.target.value)} />
      </label>
      <div className="flex flex-wrap gap-3">
        <label>From <input className="doodle-input" type="date" required max={to} value={from} onChange={e => setFrom(e.target.value)} /></label>
        <label>To <input className="doodle-input" type="date" required min={from} value={to} onChange={e => setTo(e.target.value)} /></label>
      </div>
      <button className="doodle-button" disabled={!objective.trim()}>Request review</button>
    </form>
  );
}

function PolicyForm({ policy, submit }: { policy: Policy; submit: Submit }) {
  const [mode, setMode] = useState(policy.mode);
  const [requireApproval, setApproval] = useState(policy.requireApproval);
  return (
    <form aria-label={`Policy for ${policy.source}`} className="flex flex-wrap gap-2 items-center border-t pt-2" onSubmit={event => {
      event.preventDefault();
      submit({ path: "/policy", body: { ...policy, mode, requireApproval } });
    }}>
      <label>From {policy.source}
        <select className="doodle-input ml-2" value={mode} onChange={e => setMode(e.target.value as Policy["mode"])}>
          <option value="Disabled">Disabled</option>
          <option value="ManualOnly">Manual only</option>
          <option value="AutomaticAndManual">Automatic and manual</option>
        </select>
      </label>
      <label><input type="checkbox" checked={requireApproval} onChange={e => setApproval(e.target.checked)} /> Require approval</label>
      <button className="doodle-button" disabled={mode === policy.mode && requireApproval === policy.requireApproval}>Save policy</button>
    </form>
  );
}
