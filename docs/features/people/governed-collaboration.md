# Governed agent collaboration

## Implementation plan

1. Replace the two Finance hand-off switches with one HR-owned policy: Disabled,
   Manual requests only, or Automatic and manual. Preserve the effective policy
   of existing settings. Keep the master switch, daily budget and deduplication.
2. Record who initiated each hand-off and enforce the receiving policy at queue
   time and again before analysis. Incoming runs cannot execute HR actions:
   Read Only stays Read Only, and Fully Autonomous is capped at Propose Pending.
3. Show request eligibility, progress and an aggregate decision outcome in
   Finance. Do not expose HR findings, employee identifiers, or links into People.
4. Let authorized Manufacturing operators request a review of published daily
   roster gaps from Workforce. HR can decline these manual requests independently
   of Finance. Manufacturing gets status and the existing published roster,
   not HR proposals or employee data beyond its existing operational view.
5. Test policy and autonomy matrices, role and response boundaries, retries,
   and event-driven status updates. Deploy service changes only when the
   existing environment can support them.

Automatic Manufacturing referrals and new Manufacturing ↔ Finance actions are
not wired to speculative signals. Manufacturing already receives published HR
rosters, and existing HR coverage triggers can review changes within People.

## Demo walkthrough

- As Paula, select **Manual requests only** in **People → AI HR Assistant**.
  As Wendy, request an HR review from a Finance proposal tagged for HR.
  **Show HR review history** keeps the shared outcome visible after the Finance
  proposal leaves the pending list. Switch to **Automatic and manual** to
  demonstrate the AI Finance Manager submitting a new tagged proposal itself.
- As Peter, open **Execute → Workforce** and select a day with a published
  roster and a staffing gap. Select **Request HR review**. Back in People, Paula
  can inspect the run and review the proposed drafts. Manufacturing sees only
  the shared decision counts and the published roster.
- Change either receiver setting to decline new requests. A pending inbound
  run rechecks the settings when picked up; it never has authority to publish
  HR drafts or approve timecards on its own.
