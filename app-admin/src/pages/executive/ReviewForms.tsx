import { useState } from "react";
import { useNavigate, useSearchParams } from "react-router-dom";
import { departments, type Department, type Policy, type ReviewInbox, type Submit } from "@/services/businessReviews";
import { canFollowUp } from "./reviewState";

const templates: Record<string, { objective: string; scope: Department[] }> = {
  Profitability: {
    objective: "Reconcile revenue and cost evidence. Explain margin risks without counting overtime twice.",
    scope: [...departments],
  },
  "Working capital": {
    objective: "Which inventory and cash movements tie up working capital?",
    scope: ["Finance", "Manufacturing"],
  },
  "Workforce costs": {
    objective: "Assess aggregate workforce costs and overtime against staffing needs.",
    scope: ["Finance", "People"],
  },
  Capacity: {
    objective: "Where do production capacity and staffing constraints overlap?",
    scope: ["Manufacturing", "People"],
  },
  Fulfilment: {
    objective: "Which stock or staffing constraints put fulfilment at risk?",
    scope: ["Manufacturing", "People"],
  },
  Recruitment: {
    objective: "Assess recruitment needs and the affordability of proposed hires.",
    scope: ["People", "Finance"],
  },
  Quarterly: {
    objective: "Summarize quarterly performance, evidence gaps and cross-department priorities.",
    scope: [...departments],
  },
  Custom: { objective: "", scope: [] },
};

const consultations = {
  Finance: {
    People: "Review aggregate overtime costs and staffing options.",
    Manufacturing: "Assess inventory pressure and opportunities to release working capital.",
  },
  People: {
    Finance: "Assess the cost and affordability of hiring.",
    Manufacturing: "Check shift feasibility against production demand.",
  },
};

type Props = { data: ReviewInbox; submit: Submit };

export function Advisor({ data, submit }: Props) {
  const navigate = useNavigate();
  const [params] = useSearchParams();
  const parent = data.items.find(item => item.id === params.get("parent") && canFollowUp(item));
  const [template, setTemplate] = useState(parent ? "Custom" : "Profitability");
  const [objective, setObjective] = useState(templates[template].objective);
  const [scope, setScope] = useState(parent?.departments ?? templates[template].scope);
  const [from, setFrom] = useState(parent?.from ?? "");
  const [to, setTo] = useState(parent?.to ?? "");
  if (params.has("parent") && !parent) return <p role="alert">The original review is unavailable.</p>;
  const allowed = parent?.departments ?? departments;
  return (
    <form className="doodle-card p-5 space-y-4" onSubmit={event => {
      event.preventDefault();
      submit({ path: "", body: { objective: objective.trim(), from, to, departments: scope, parentId: parent?.id } },
        () => navigate("/executive/reviews"));
    }}>
      <h2 className="text-xl font-bold">{parent ? `Follow-up to ${parent.id}: ${parent.objective}` : "Start a read-only review"}</h2>
      <p>Choose the reporting window and which specialists may contribute. Dispatch requires authorization.</p>
      <label className="block">Review template
        <select className="doodle-input ml-2" value={template} onChange={event => {
          const choice = event.target.value;
          setTemplate(choice);
          setObjective(templates[choice].objective);
          setScope(templates[choice].scope.filter(department => allowed.includes(department)));
        }}>
          {Object.keys(templates).map(name => <option key={name}>{name}</option>)}
        </select>
      </label>
      <label className="block">Objective
        <textarea required maxLength={500} aria-describedby="review-objective-hint" className="doodle-input block w-full" value={objective} onChange={e => setObjective(e.target.value)} />
      </label>
      <p id="review-objective-hint" className="text-sm">Business questions only. Do not include personal data, pay details or credentials.</p>
      <div className="flex flex-wrap gap-4">
        <label>From <input type="date" required readOnly={!!parent} max={to} value={from} className="doodle-input" onChange={e => setFrom(e.target.value)} /></label>
        <label>To <input type="date" required readOnly={!!parent} min={from} value={to} className="doodle-input" onChange={e => setTo(e.target.value)} /></label>
      </div>
      <fieldset className="flex flex-wrap gap-4">
        <legend>Permitted departments (at least one)</legend>
        {allowed.map(department => <label key={department}>
          <input type="checkbox" checked={scope.includes(department)} onChange={e => setScope(e.target.checked
            ? [...scope, department] : scope.filter(value => value !== department))} /> {department}
        </label>)}
      </fieldset>
      <button className="doodle-button doodle-button-primary disabled:opacity-50" disabled={!objective.trim() || !scope.length}>
        {parent ? "Request follow-up" : "Request review"}
      </button>
    </form>
  );
}

export function DepartmentControls({ data, submit }: Props) {
  const { actor } = data;
  if (actor !== "Finance" && actor !== "People") return null;
  const targets = departments.filter(department => department !== actor);
  return (
    <div className="grid gap-5 lg:grid-cols-2">
      <Consultation prompts={consultations[actor]} targets={targets} submit={submit} />
      <section className="doodle-card p-4 space-y-3">
        <h2 className="text-xl font-bold">Incoming requests to {actor}</h2>
        <p>Applies only to new review requests, not existing hand-offs or operational approvals.</p>
        {["Executive", ...targets].map(source => {
          const policy = data.policies.find(item => item.source === source && item.target === actor)
            ?? { source, target: actor, mode: "ManualOnly", requireApproval: true };
          return <ReceiverPolicy key={`${source}:${policy.mode}:${policy.requireApproval}`} policy={policy} submit={submit} />;
        })}
      </section>
    </div>
  );
}

function Consultation({ targets, prompts, submit }: { targets: Department[]; prompts: Record<string, string>; submit: Submit }) {
  const [target, setTarget] = useState(targets[0]);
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
          setTarget(event.target.value as Department);
          setObjective(prompts[event.target.value]);
        }}>
          {targets.map(item => <option key={item}>{item}</option>)}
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

function ReceiverPolicy({ policy, submit }: { policy: Policy; submit: Submit }) {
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
