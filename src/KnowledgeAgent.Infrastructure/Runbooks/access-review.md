# Access review policy

## Scope

Every production system that stores customer data is reviewed quarterly. Reviews cover human
accounts, service accounts and group memberships.

## Responsibilities

- The system owner prepares the review and confirms that every account is still required.
- The security team samples at least ten percent of decisions and checks that evidence was kept.
- Line managers approve access for their own reports; nobody approves their own access.

## Procedure

1. Export the current access list from the identity provider.
2. Compare it with the joiners, movers and leavers report for the quarter.
3. Remove access that cannot be justified. Removal is effective immediately; a delayed cache may
   keep a permission visible for up to five minutes, but authorization itself is rechecked on every
   request.
4. Record the review outcome, the approvers and the removal count in the compliance tracker.

## Evidence retention

Review evidence is kept for three years. Audit records are retained for one year and contain
identifiers, actions and counts only; they never contain document text or customer data.

## Exceptions

Temporary elevated access is limited to 72 hours and requires an expiry date on the grant. The
security team reconciles expired exceptions weekly.
