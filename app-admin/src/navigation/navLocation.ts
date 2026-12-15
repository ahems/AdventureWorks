import { ALL_NAV_ITEMS, NAV_SECTIONS, type NavAccess, type NavItem, type NavSection } from "./navConfig";

export interface NavLocation {
  section: NavSection;
  item: NavItem;
  /** True on a detail route such as /product/5 rather than the item's own page. */
  isDetail: boolean;
}

function matchLength(pathname: string, item: NavItem): { length: number; isDetail: boolean } {
  let best = { length: 0, isDetail: false };
  if (item.to && (pathname === item.to || pathname.startsWith(item.to + "/"))) {
    best = { length: item.to.length, isDetail: pathname !== item.to };
  }
  for (const prefix of item.alsoMatches ?? []) {
    if (pathname.startsWith(prefix) && prefix.length > best.length) {
      best = { length: prefix.length, isDetail: true };
    }
  }
  return best;
}

/** The section and item that own `pathname` (longest prefix wins), or null. */
export function findNavLocation(pathname: string): NavLocation | null {
  let found: NavLocation | null = null;
  let bestLength = 0;
  for (const section of NAV_SECTIONS) {
    for (const item of section.items) {
      const { length, isDetail } = matchLength(pathname, item);
      if (length > bestLength) {
        bestLength = length;
        found = { section, item, isDetail };
      }
    }
  }
  return found;
}

export type CanFn = (scope: string) => boolean;

export function isAllowed(access: NavAccess | undefined, can: CanFn): boolean {
  return !access || can(access.scope);
}

/** Internal item or an external item whose URL is configured. */
export function isVisible(item: NavItem): boolean {
  return !!item.to || !!item.href?.();
}

export function visibleItems(section: NavSection): NavItem[] {
  return section.items.filter(isVisible);
}

/** Where a section link goes: its landing, or the first item this persona can open. */
export function getLanding(section: NavSection, can: CanFn): { to: string; locked: boolean } {
  const landing = section.items.find((i) => i.to === section.landing);
  if (landing && isAllowed(landing.access, can)) return { to: section.landing, locked: false };
  const first = section.items.find((i) => i.to && isAllowed(i.access, can));
  if (first?.to) return { to: first.to, locked: false };
  return { to: section.landing, locked: true };
}

export function findItemById(id: string): NavItem | undefined {
  return ALL_NAV_ITEMS.find((i) => i.id === id);
}

/**
 * Quick Find ranking (cmdk `filter`). Every search word must appear in the label
 * (`value`) or the keywords; label hits outrank keyword and description hits. The
 * default fuzzy scorer matched scattered letters across long descriptions.
 */
export function quickFindScore(value: string, search: string, keywords: string[] = []): number {
  const words = search.toLowerCase().split(/\s+/).filter(Boolean);
  if (!words.length) return 1;
  const label = value.toLowerCase();
  const labelWords = label.split(/[^a-z0-9]+/);
  const extra = keywords.join(" ").toLowerCase();
  let score = 0;
  for (const word of words) {
    if (labelWords.some((w) => w.startsWith(word))) score += 3;
    else if (label.includes(word)) score += 2;
    else if (extra.includes(word)) score += 1;
    else return 0;
  }
  return score / (3 * words.length);
}
