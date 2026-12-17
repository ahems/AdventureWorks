import { useEffect, useRef, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Link, useLocation } from "react-router-dom";
import AdminHeader from "@/components/AdminHeader";
import Footer from "@/components/Footer";
import { DetailPageSkeleton } from "@/components/LoadingSkeletons";
import { useAuth } from "@/context/AuthContext";
import { useScopeChecker } from "@/hooks/useCan";
import { Scopes } from "@/lib/permissions";
import { findNavLocation } from "@/navigation/navLocation";
import { getReviews, postReview, type Actor, type ReviewInbox, type Submit } from "@/services/businessReviews";
import { Advisor, DepartmentControls } from "./ReviewForms";
import { ReviewCase } from "./ReviewCase";
import { needsDecision, stage } from "./reviewState";

type View = "reviews" | "advisor" | "recommendations" | "memory" | "collaboration";
const actors: Record<string, Actor> = {
  "executive-admin": "Executive",
  "finance-admin": "Finance",
  "hr-admin": "People",
  "it-admin": "Diagnostics",
};

export default function BusinessReviewsPage({ view }: { view: View }) {
  const { user } = useAuth();
  const can = useScopeChecker();
  const actor = actors[user?.appRole];
  const item = findNavLocation(useLocation().pathname)?.item;
  const allowed = actor && item?.access && can(item.access.scope) &&
    (view === "collaboration" || actor === "Executive") &&
    (actor !== "Diagnostics" || can(Scopes.CollaborationDiagnostics));
  return (
    <div className="min-h-screen flex flex-col">
      <AdminHeader />
      <main className="container mx-auto flex-1 space-y-5 px-4 py-6 font-doodle text-doodle-text">
        <h1 className="font-bold text-3xl">{item?.label}</h1>
        {allowed
          ? <Workspace key={`${user.id}:${actor}:${view}`} actor={actor} userId={user.id} view={view} />
          : <p role="alert">You do not have access to this workspace.</p>}
      </main>
      <Footer />
    </div>
  );
}

function Workspace({ actor, userId, view }: { actor: Actor; userId: string; view: View }) {
  const client = useQueryClient();
  const key = ["business-reviews", userId, actor];
  const query = useQuery({
    queryKey: key, queryFn: ({ signal }) => getReviews(signal), retry: false, gcTime: 0,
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
  if (query.error || !data || data.actor !== actor) return <p role="alert">Business reviews are unavailable for this session.</p>;
  if (actor === "Diagnostics") return <Diagnostics items={data.items} />;
  return (
    <>
      {mutation.error && <p role="alert" className="text-doodle-accent">{mutation.error.message}</p>}
      <p role="status">{mutation.isPending ? "Saving…" : mutation.isSuccess ? "Review change saved." : null}</p>
      <fieldset disabled={mutation.isPending} className="min-w-0 space-y-5">
        {view === "advisor" ? <Advisor data={data} submit={submit} />
          : view === "memory" ? <Memory data={data} submit={submit} />
          : <ReviewList view={view} data={data} submit={submit} />}
      </fieldset>
    </>
  );
}

type WorkspaceProps = { data: ReviewInbox; submit: Submit };

function ReviewList({ data, submit, view }: WorkspaceProps & { view: View }) {
  const can = useScopeChecker();
  const { items, actor } = data;
  const inbox = view === "collaboration";
  const [filter, setFilter] = useState(inbox ? "My decisions" : "All");
  const [lastExpiry, setLastExpiry] = useState(0);
  useEffect(() => {
    const now = Date.now();
    const next = Math.min(...items.map(item => Date.parse(item.expiresAt)).filter(time => time > now));
    if (next - now > 2_147_483_647) return;
    const timer = setTimeout(() => setLastExpiry(next), next - now + 1);
    return () => clearTimeout(timer);
  }, [items, lastExpiry]);
  const cases = view === "recommendations" ? items.filter(item =>
    ["Ready", "Partial", "Completed"].includes(item.status) || item.tasks.some(task => task.recommendation))
    : items.filter(item => actor === "Executive" || item.origin === actor || item.tasks.some(task => task.department === actor));
  const filters = ["All", "My decisions", "Active", "Waiting", "Closed"];
  const select = (name: string) => cases.filter(item => name === "All" ||
    (name === "My decisions" ? needsDecision(item, actor) : stage(item) === name));
  const visible = select(filter);
  return (
    <>
      {inbox && <>
        <h2 className="font-bold text-xl">{actor} decision inbox</h2>
        <p>Only the named review revision can proceed. Tool invocation and business execution are not authorized here.</p>
      </>}
      {view === "reviews" && can(Scopes.ExecutiveWrite) &&
        <Link className="doodle-button doodle-button-primary inline-block" to="/executive/advisor">New review</Link>}
      {view === "recommendations" && <p>Identified costs are not savings. Compare only like-for-like outcomes within each review.</p>}
      <div className="grid grid-cols-2 gap-3 md:grid-cols-5" aria-label="Review filters">
        {filters.map(name => (
          <button key={name} className={`doodle-card p-3 text-left ${filter === name ? "ring-2 ring-doodle-green" : ""}`}
            aria-pressed={name === filter} onClick={() => setFilter(name)}>
            {name}<strong className="block text-2xl">{select(name).length}</strong>
          </button>
        ))}
      </div>
      {!visible.length && <p>No reviews in this view.</p>}
      {visible.map(review => <ReviewCase key={`${review.id}:${review.revision}`} actor={actor} review={review}
        lessons={data.lessons} submit={submit} />)}
      {inbox && <DepartmentControls data={data} submit={submit} />}
    </>
  );
}

function Memory({ data, submit }: WorkspaceProps) {
  const can = useScopeChecker();
  const manage = can(Scopes.MemoryManage);
  const used = new Set(data.lessons.map(lesson => lesson.reviewId));
  const sources = data.items.filter(item => item.origin === "Executive" && item.status === "Completed" &&
    !used.has(item.id) && item.tasks.some(task => task.status === "Accepted" && task.costs?.length > 0));
  return (
    <>
      <p>Only reviewed operational lessons belong here. No personal, pay, attendance, customer or credential data.</p>
      {manage && <form className="doodle-card p-4 space-y-3" onSubmit={event => {
        event.preventDefault();
        const form = event.currentTarget;
        const fields = new FormData(form);
        const source = sources.find(item => item.id === fields.get("review"));
        const text = data.lessonOptions.find(option => option === fields.get("lesson"));
        if (source && text) submit({ path: `/${encodeURIComponent(source.id)}/memory`, body: { action: "approve", text } },
          () => form.reset());
      }}>
        <h2 className="text-xl font-bold">Approve a lesson</h2>
        {!sources.length && <p>No unused completed executive review has an accepted task with cost evidence.</p>}
        <label className="block">Supporting review
          <select name="review" className="doodle-input w-full" required defaultValue="">
            <option value="">Choose evidence…</option>
            {sources.map(item => <option key={item.id} value={item.id}>{item.id} · {item.objective}</option>)}
          </select>
        </label>
        <label className="block">Curated lesson
          <select name="lesson" className="doodle-input w-full" required defaultValue="">
            <option value="">Choose a verified lesson…</option>
            {data.lessonOptions.map(text => <option key={text}>{text}</option>)}
          </select>
        </label>
        <button className="doodle-button" disabled={!sources.length || !data.lessonOptions.length}>Approve lesson</button>
      </form>}
      {!data.lessons.length && <p>No lessons recorded.</p>}
      {data.lessons.map(lesson => <article key={lesson.id} className="doodle-card space-y-2 p-4">
        <h2 className="font-bold">{lesson.text}</h2>
        <p>Source {lesson.reviewId} · {lesson.status} · Expires {new Date(lesson.expiresAt).toLocaleString()}</p>
        {manage && !["Forgotten", "Retired", "Expired"].includes(lesson.status) &&
          <button className="doodle-button" onClick={() => submit({
            path: `/${encodeURIComponent(lesson.reviewId)}/memory`, body: { action: "forget", lessonId: lesson.id },
          })}>Forget lesson</button>}
      </article>)}
    </>
  );
}

function Diagnostics({ items }: Pick<ReviewInbox, "items">) {
  const [lastSignal, setLastSignal] = useState<string>();
  useEffect(() => {
    const recordSignal = (event: Event) => {
      if (event instanceof CustomEvent && event.detail?.group === "business-reviews") {
        setLastSignal(new Date().toLocaleString());
      }
    };
    window.addEventListener("webpubsub", recordSignal);
    return () => window.removeEventListener("webpubsub", recordSignal);
  }, []);
  return (
    <section className="space-y-4">
      <h2 className="text-xl font-bold">Collaboration diagnostics</h2>
      <p role="status">Latest business-reviews signal: {lastSignal ?? "None observed on this page"}</p>
      <p>Only reported technical evidence is shown. Token counts are usage, not billing amounts.</p>
      {!items.length && <p>No review activity recorded.</p>}
      {items.map(({ id, revision, createdAt, status, tasks, checkpointId, history }) => (
        <article key={id} className="doodle-card p-4 overflow-x-auto">
          <h3 className="font-bold">{id} · Revision {revision} · {status}</h3>
          <p>{new Date(createdAt).toLocaleString()}</p>
          {checkpointId && <p>Framework checkpoint · {checkpointId}</p>}
          {history?.map((item, i) => <p key={i}>{new Date(item.at).toLocaleString()} · {item.actor} · {item.action}</p>)}
          <table className="text-left w-full">
            <caption className="sr-only">Task evidence for {id}</caption>
            <thead><tr>{["Department", "Status", "Protocol", "Duration (ms)", "Tokens", "Trace ID"].map(name =>
              <th className="p-2" key={name}>{name}</th>)}</tr></thead>
            <tbody>{tasks.map(task => <tr key={task.department} className="border-t">
              {[task.department, task.status, task.protocol, task.durationMs, task.tokens, task.traceId].map((value, index) =>
                <td className="p-2" key={index}>{value ?? "Not reported"}</td>)}
            </tr>)}</tbody>
          </table>
        </article>
      ))}
    </section>
  );
}
