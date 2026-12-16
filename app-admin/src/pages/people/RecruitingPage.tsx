import React from "react";
import { BriefcaseBusiness, GraduationCap } from "lucide-react";
import { CardGridSkeleton, DetailPageSkeleton } from "@/components/LoadingSkeletons";
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from "@/components/ui/sheet";
import { Badge, Empty, ErrorCard, PeoplePage, inputClass } from "@/components/people/PeopleUi";
import { useRecruitingCandidate, useRecruitingCandidates } from "@/hooks/usePeople";
import { formatDate } from "@/services/peopleService";

const CandidateDrawer = ({ id, onClose }: { id: number | null; onClose: () => void }) => {
  const candidate = useRecruitingCandidate(id);
  const c = candidate.data;
  return (
    <Sheet open={id != null} onOpenChange={(open) => !open && onClose()}>
      <SheetContent className="w-full sm:max-w-xl overflow-y-auto">
        {candidate.isLoading ? (
          <DetailPageSkeleton />
        ) : candidate.error ? (
          <ErrorCard error={candidate.error} />
        ) : c ? (
          <>
            <SheetHeader className="mb-3">
              <SheetTitle className="font-doodle text-2xl">{c.name}</SheetTitle>
              <SheetDescription className="font-doodle">
                {c.currentTitle ?? "Candidate"}
                {c.yearsExperience != null && ` · ${c.yearsExperience} years' experience`}
              </SheetDescription>
            </SheetHeader>
            {c.summary && <p className="font-doodle text-sm mb-3">{c.summary}</p>}
            {c.skills.length > 0 && (
              <div className="flex flex-wrap gap-1 mb-3">
                {c.skills.map((s) => (
                  <Badge key={s} className="border-doodle-blue text-doodle-blue">{s}</Badge>
                ))}
              </div>
            )}
            {c.education && (
              <p className="font-doodle text-sm mb-3 flex items-center gap-1">
                <GraduationCap className="w-4 h-4" /> {c.education}
              </p>
            )}
            <h3 className="font-doodle font-bold mb-1">Employment</h3>
            {c.employment.length ? (
              <ol className="border-l-2 border-doodle-text/30 ml-2 space-y-2">
                {c.employment.map((e, i) => (
                  <li key={`${e.employer}-${i}`} className="pl-3">
                    <p className="font-doodle text-sm font-bold">{e.title} · {e.employer}</p>
                    <p className="font-doodle text-xs text-doodle-text/60">
                      {e.startDate ? formatDate(e.startDate) : "?"} – {e.endDate ? formatDate(e.endDate) : "present"}
                    </p>
                    {e.summary && <p className="font-doodle text-xs">{e.summary}</p>}
                  </li>
                ))}
              </ol>
            ) : (
              <Empty>No employment history on the résumé.</Empty>
            )}
            <p className="font-doodle text-[11px] text-doodle-text/50 mt-4">
              Contact details are not shown. Updated {formatDate(c.modifiedDate)}.
            </p>
          </>
        ) : null}
      </SheetContent>
    </Sheet>
  );
};

const RecruitingPage = () => {
  const candidates = useRecruitingCandidates();
  const [open, setOpen] = React.useState<number | null>(null);
  const [search, setSearch] = React.useState("");
  const term = search.trim().toLowerCase();
  const items = (candidates.data?.items ?? []).filter(
    (c) =>
      !term ||
      c.name.toLowerCase().includes(term) ||
      (c.currentTitle ?? "").toLowerCase().includes(term) ||
      c.skills.some((s) => s.toLowerCase().includes(term)),
  );

  return (
    <PeoplePage icon={BriefcaseBusiness} title="Recruiting" subtitle="Job candidates parsed from their résumés. Read-only.">
      <input
        className={`${inputClass} w-full max-w-md mb-4`}
        placeholder="Filter by name, title or skill"
        aria-label="Filter candidates"
        value={search}
        onChange={(e) => setSearch(e.target.value)}
      />
      {candidates.isLoading ? (
        <CardGridSkeleton count={6} />
      ) : candidates.error ? (
        <ErrorCard error={candidates.error} />
      ) : items.length ? (
        <div className="grid md:grid-cols-2 lg:grid-cols-3 gap-4">
          {items.map((c) => (
            <button
              key={c.jobCandidateId}
              type="button"
              className="doodle-card p-4 text-left hover:-translate-y-0.5 transition-transform"
              onClick={() => setOpen(c.jobCandidateId)}
            >
              <p className="font-doodle font-bold text-lg">{c.name}</p>
              <p className="font-doodle text-sm text-doodle-text/70">
                {c.currentTitle ?? "Candidate"}
                {c.yearsExperience != null && ` · ${c.yearsExperience} yrs`}
              </p>
              {c.summary && <p className="font-doodle text-xs text-doodle-text/60 mt-1 line-clamp-3">{c.summary}</p>}
              <div className="flex flex-wrap gap-1 mt-2">
                {c.skills.slice(0, 5).map((s) => (
                  <Badge key={s} className="border-doodle-blue text-doodle-blue">{s}</Badge>
                ))}
              </div>
            </button>
          ))}
        </div>
      ) : (
        <Empty>No candidates.</Empty>
      )}
      <CandidateDrawer id={open} onClose={() => setOpen(null)} />
    </PeoplePage>
  );
};

export default RecruitingPage;
