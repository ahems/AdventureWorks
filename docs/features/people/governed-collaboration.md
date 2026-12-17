# Governed agent collaboration

## Operational hand-offs

1. HR owns the Finance hand-off policy: Disabled, Manual requests only, or
   Automatic and manual. The HR assistant's master switch, daily budget and
   deduplication still apply.
2. The hand-off records its initiator and checks the receiving policy at queue
   time and before analysis. Incoming runs cannot execute HR actions:
   Read Only stays Read Only, and Fully Autonomous is capped at Propose Pending.
3. Finance sees eligibility, progress and an aggregate decision outcome, not
   HR findings, employee identifiers or links into People.
4. Authorized Manufacturing operators can request a review of published daily
   roster gaps from Workforce. HR can disable these manual requests independently
   of Finance. Manufacturing gets status and the existing published roster,
   not HR proposals or employee data beyond its existing operational view.

Manufacturing receives published HR rosters and People coverage triggers can
review changes within HR. The Business Management Portal's **Executive → Agent
Collaboration** page uses separate receiver policies for [business reviews and
departmental consultations](../executive/business-reviews.md), including supported
automatic referrals. Those policies do not change these existing hand-offs.

## Walkthrough with seeded accounts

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
