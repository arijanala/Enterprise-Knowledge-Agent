# Incident response guide

## Severity levels

| Severity | Definition | Response |
| --- | --- | --- |
| SEV-1 | Customer-facing outage or data loss | Immediate page, incident commander assigned |
| SEV-2 | Partial degradation with a workaround | Acknowledge within 15 minutes |
| SEV-3 | Internal impact only | Handle in business hours |

## Roles

- **Incident commander** coordinates and decides. They do not debug.
- **Communications lead** posts updates to the status page every 30 minutes for SEV-1.
- **Scribe** keeps the timeline in the incident ticket.

## Timeline

1. Acknowledge the alert and open an incident ticket with the severity.
2. Record the customer impact window as soon as it is known.
3. Post the first status update within 15 minutes.
4. Stabilise first, diagnose second. A rollback that restores service is a valid fix.
5. Close the incident only after the status page is updated and monitoring is stable for 30 minutes.

## After the incident

A blameless review is due within five working days for every SEV-1 and SEV-2. The review lists
what happened, what helped, what hindered, and at most three follow-up actions with owners.
