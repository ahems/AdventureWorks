import React from "react";
import { ChevronDown, ChevronRight, Users } from "lucide-react";
import { TableSkeleton } from "@/components/LoadingSkeletons";
import { Badge, Empty, ErrorCard } from "@/components/people/PeopleUi";
import { useOrgChart } from "@/hooks/usePeople";
import { buildOrgTree, type TreeNode } from "@/lib/people";

/** Span-of-control colouring: wide spans (> 10) are flagged. */
const spanClass = (n: number) =>
  n > 10 ? "border-doodle-accent text-doodle-accent" : n >= 6 ? "border-amber-500 text-amber-700" : "border-doodle-blue text-doodle-blue";

const OrgNode = ({ node, depth, onOpen }: { node: TreeNode; depth: number; onOpen: (id: number) => void }) => {
  const [open, setOpen] = React.useState(depth < 2);
  const hasChildren = node.children.length > 0;
  return (
    <li>
      <div className="flex items-center gap-1.5 py-0.5">
        {hasChildren ? (
          <button
            type="button"
            className="p-0.5"
            aria-label={open ? `Collapse ${node.fullName}` : `Expand ${node.fullName}`}
            aria-expanded={open}
            onClick={() => setOpen((o) => !o)}
          >
            {open ? <ChevronDown className="w-4 h-4" /> : <ChevronRight className="w-4 h-4" />}
          </button>
        ) : (
          <span className="w-5" />
        )}
        <button
          type="button"
          className="font-doodle text-sm text-left hover:underline"
          onClick={() => onOpen(node.businessEntityId)}
        >
          <span className="font-bold">{node.fullName}</span>
          <span className="text-doodle-text/60"> · {node.jobTitle}</span>
        </button>
        {node.directReports > 0 && (
          <Badge className={spanClass(node.directReports)} title="Span of control (direct reports)" data-testid="span-badge">
            <Users className="w-3 h-3" /> {node.directReports}
          </Badge>
        )}
      </div>
      {open && hasChildren && (
        <ul className="ml-5 border-l border-doodle-text/20 pl-2">
          {node.children.map((c) => (
            <OrgNode key={c.businessEntityId} node={c} depth={depth + 1} onOpen={onOpen} />
          ))}
        </ul>
      )}
    </li>
  );
};

export const OrgChartTab = ({ onOpen }: { onOpen: (id: number) => void }) => {
  const chart = useOrgChart();
  const roots = React.useMemo(() => buildOrgTree(chart.data?.nodes ?? []), [chart.data]);
  if (chart.isLoading) return <TableSkeleton rows={10} cols={2} />;
  if (chart.error) return <ErrorCard error={chart.error} />;
  return (
    <div className="doodle-card p-4" data-testid="org-chart">
      <p className="font-doodle text-xs text-doodle-text/60 mb-2">
        Badges show span of control; amber is 6–10 direct reports, red is more than 10. Click a name to open the profile.
      </p>
      {roots.length ? (
        <ul>
          {roots.map((r) => (
            <OrgNode key={r.businessEntityId} node={r} depth={0} onOpen={onOpen} />
          ))}
        </ul>
      ) : (
        <Empty>No current employees.</Empty>
      )}
    </div>
  );
};
