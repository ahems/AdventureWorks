import { useState } from "react";
import { Link } from "react-router-dom";
import { useScopeChecker } from "@/hooks/useCan";
import { Scopes } from "@/lib/permissions";
import type { Actor, Decision, Review, ReviewInbox, ReviewTask, Submit } from "@/services/businessReviews";
import { canFollowUp, expired, ready, stage, waitingTasks } from "./reviewState";

const label = (value: string) => value.replace(/([a-z])([A-Z])/g, "$1 $2");
const usd = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD" });
const money = (amount?: number) => amount == null ? "Not recorded" : usd.format(amount);

function SpecialistGraph({ review }: { review: Review }) {
  return (
    <figure aria-live="polite" className="rounded-lg bg-doodle-text/5 p-3 text-center">
      <figcaption className="font-bold">{review.origin} request</figcaption>
      <ol className="flex flex-wrap justify-center gap-2">
        {review.departments.map(department => {
          const task = review.tasks.find(item => item.department === department);
          return (
            <li key={department} className="flex-1 min-w-36">
              <span aria-hidden="true">↓</span>
              <div className="border-2 border-doodle-text bg-background p-2">
                <strong>{department}</strong> · {task ? label(task.status) : "No task recorded"}
              </div>
              <span aria-hidden="true">↓</span>
            </li>
          );
        })}
      </ol>
      <p className="font-bold">Review · {label(review.status)}</p>
    </figure>
  );
}

function Outcomes({ review }: { review: Review }) {
  const { identifiedCostUsd, estimatedUsd, actualUsd } = review;
  return (
    <dl className="grid sm:grid-cols-2 xl:grid-cols-4 gap-2">
      {[
        ["Identified cost", money(identifiedCostUsd)],
        ["Estimated opportunity", money(estimatedUsd)],
        ["Measured outcome", money(actualUsd)],
        ["Actual minus estimate", estimatedUsd == null || actualUsd == null ? "Not comparable" : money(actualUsd - estimatedUsd)],
      ].map(([name, value]) => (
        <div className="border-l-4 border-doodle-green px-3" key={name}>
          <dt>{name}</dt><dd className="font-bold text-lg">{value}</dd>
        </div>
      ))}
    </dl>
  );
}

function AmountDecision({ endorse, decide }: { endorse: boolean; decide: (change: Decision) => void }) {
  const [amount, setAmount] = useState("");
  return (
    <form className="space-y-2 border-t pt-3" onSubmit={event => {
      event.preventDefault();
      if (endorse) decide({ action: "endorse", amountUsd: amount ? Number(amount) : undefined });
      else if (amount) decide({ action: "measure", amountUsd: Number(amount) });
    }}>
      <p>{endorse
        ? "Endorsement requests departmental decisions. It does not authorize an operational change."
        : "Record only a verified outcome for the same period and scope as the estimate."}</p>
      <label>{endorse ? "Estimated opportunity (USD, optional)" : "Measured outcome (USD)"}
        <input className="doodle-input mx-2" type="number" step="0.01" required={!endorse} value={amount} onChange={e => setAmount(e.target.value)} />
      </label>
      <button className="doodle-button">{endorse ? "Endorse recommendations" : "Record outcome"}</button>
    </form>
  );
}

function TaskCard({ task, actor, ongoing, decide }: {
  task: ReviewTask; actor: Actor; ongoing: boolean; decide: (change: Decision) => void;
}) {
  const consent = task.status === "AwaitingConsent";
  return (
    <section className="border-l-4 border-doodle-blue pl-3 space-y-2">
      <h4 className="font-bold">{task.department} · {label(task.status)}</h4>
      {task.summary && <p>{task.summary}</p>}
      {task.recommendation && <p><strong>Recommendation:</strong> {task.recommendation}</p>}
      {actor === "Executive" && task.costs?.length > 0 && (
        <ul aria-label={`${task.department} cost evidence`}>
          {task.costs.map(cost => <li key={`${cost.component}:${cost.evidenceId}`}>
            {cost.component} · {money(cost.amountUsd)} · Evidence {cost.evidenceId}
          </li>)}
        </ul>
      )}
      {ongoing && actor === task.department && waitingTasks.includes(task.status) && <>
        <p>{consent
          ? "Delegation consent · Accept to allow this read-only consultation. Reject to withhold your department’s participation."
          : "Business proposal · Reject to decline this recommendation. Acceptance records agreement only. Execute separately in the department service."}</p>
        <div className="flex gap-2">
          <button className="doodle-button" onClick={() => decide({ action: "accept", department: task.department })}>Accept</button>
          <button className="doodle-button" onClick={() => decide({ action: "reject", department: task.department })}>Reject</button>
        </div>
      </>}
    </section>
  );
}

export function ReviewCase({ review, actor, lessons, submit }: {
  review: Review; actor: Actor; lessons: ReviewInbox["lessons"]; submit: Submit;
}) {
  const can = useScopeChecker();
  const executive = actor === "Executive";
  const approver = executive && review.origin === "Executive" && can(Scopes.ExecutiveApprove);
  const ongoing = stage(review) !== "Closed";
  const owner = review.origin === actor && ongoing;
  const decide = (change: Decision) => {
    if (change.action !== "measure" && change.action !== "compare" && change.action !== "escalate" && expired(review)) return;
    submit({ path: `/${encodeURIComponent(review.id)}/decision`, body: { revision: review.revision, ...change } });
  };
  return (
    <article className="doodle-card space-y-4 p-5 break-words">
      <header>
        <p className="font-bold text-doodle-green">{label(review.status)} · {review.origin} → {review.departments.join(", ")}</p>
        <h3 className="text-xl font-bold">{review.objective}</h3>
        <p>{review.from} – {review.to} · {review.id} · Revision {review.revision}</p>
        <p>Opened {new Date(review.createdAt).toLocaleString()} · Decision deadline {new Date(review.expiresAt).toLocaleString()}</p>
        {review.parentId && <p>Follow-up to {review.parentId}</p>}
      </header>
      {executive && review.plan && <section>
        <h4 className="font-bold">Review plan</h4>
        <p className="whitespace-pre-wrap">{Array.isArray(review.plan) ? review.plan.join("\n") : review.plan}</p>
      </section>}
      {executive && <SpecialistGraph review={review} />}
      {review.history?.length && <details>
        <summary className="cursor-pointer font-bold">Decision history</summary>
        <ol>{review.history.map((item, index) => <li key={index}>
          {new Date(item.at).toLocaleString()} · {item.actor} · {item.action}
        </li>)}</ol>
      </details>}
      {review.limitations?.length > 0 && <section className="border-l-4 border-amber-500 pl-3">
        <h4 className="font-bold">Evidence limitations</h4>
        <ul>{review.limitations.map((text, index) => <li key={index}>{text}</li>)}</ul>
      </section>}
      {review.tasks.filter(task => executive || task.department === actor || review.origin === actor).map(task =>
        <TaskCard key={task.department} task={task} actor={actor} ongoing={ongoing} decide={decide} />)}
      {review.report && (executive || review.origin === actor) && <section>
        <h4 className="font-bold">Review report</h4>
        <p className="whitespace-pre-wrap">{review.report}</p>
      </section>}
      {executive && <Outcomes review={review} />}
      {executive && review.simulatedUsd != null && (
        <p>Hypothetical 5% cost sensitivity: {money(review.simulatedUsd)}. Not estimated or measured savings.</p>
      )}
      {approver && ongoing && review.status === "Ready" && review.simulatedUsd == null && (
        <section className="space-y-2">
          <p>Local calculation only. No external tool call or business change.</p>
          <button className="doodle-button" onClick={() => decide({ action: "simulate" })}>Simulate 5% cost sensitivity</button>
        </section>
      )}
      {executive && can(Scopes.MemoryRead) && review.memoryUsed?.length > 0 && <section>
        <h4 className="font-bold">Organizational memory used</h4>
        <ul>{review.memoryUsed.map(id => {
          const lesson = lessons.find(entry => entry.id === id);
          return <li key={id}>Lesson {id}{lesson && <> · Source {lesson.reviewId} · {lesson.status}</>}</li>;
        })}</ul>
      </section>}
      {owner && review.status === "AwaitingApproval" && (!executive || approver) && (
        <section>
          <p>Continuation · Authorize this revision to request read-only delegation for the scope above. Decline to stop before dispatch.</p>
          <div className="flex gap-2 mt-2">
            <button className="doodle-button" onClick={() => decide({ action: "authorize" })}>Authorize</button>
            <button className="doodle-button" onClick={() => decide({ action: "decline" })}>Decline</button>
          </div>
        </section>
      )}
      {approver && ongoing && ready(review) && <AmountDecision endorse decide={decide} />}
      {approver && review.status === "Completed" && review.actualUsd == null &&
        review.tasks.some(task => task.status === "Accepted") && <AmountDecision endorse={false} decide={decide} />}
      {approver && review.status === "Completed" && review.identifiedCostUsd != null &&
        review.tasks.some(task => task.status === "Accepted") && <section className="space-y-2">
          <h4 className="font-bold">Observed cost movement</h4>
          <p>Compare the same components over the next equal-length closed period. A change does not prove savings.</p>
          {review.comparisons?.map(item => <p key={item.from}>
            {item.from} – {item.to}: {money(item.observedUsd)} · Change from baseline {money(item.observedUsd - item.baselineUsd)}
          </p>)}
          {(review.comparisons?.length ?? 0) < 4 &&
            <button className="doodle-button" onClick={() => decide({ action: "compare" })}>Compare next period</button>}
        </section>}
      <div className="flex gap-3 flex-wrap">
        {review.escalated && <strong>Referred for executive review</strong>}
        {!executive && review.origin === actor && review.status === "Completed" && !review.escalated &&
          <button className="doodle-button" onClick={() => decide({ action: "escalate" })}>Refer to Executive Advisor</button>}
        {owner && (!executive || can(Scopes.ExecutiveWrite)) &&
          <button className="doodle-button" onClick={() => decide({ action: "cancel" })}>Cancel review</button>}
        {executive && canFollowUp(review) && can(Scopes.ExecutiveWrite) &&
          <Link className="doodle-button" to={`/executive/advisor?parent=${encodeURIComponent(review.id)}`}>Ask a follow-up</Link>}
      </div>
    </article>
  );
}
