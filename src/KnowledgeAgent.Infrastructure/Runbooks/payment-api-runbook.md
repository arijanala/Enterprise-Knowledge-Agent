# Payment API runbook

Service: `payments-api`
Owner: Payments platform team
On-call rotation: `payments-primary`

## Symptoms

- HTTP 503 responses from the public checkout endpoint.
- `payments-api` pods restarting more than twice in ten minutes.
- Queue depth on `payments.settlement` above 5,000 messages.

## First checks

1. Read the service health board. A red dependency usually explains the 503 before the
   application itself is at fault.
2. Check `payments.settlement` queue depth. A backed-up queue means the consumer is down or
   throttled, not that the API is unhealthy.
3. Check database connection pool saturation. The pool limit is 120 connections per instance; a
   saturated pool shows as `pool_timeout` in the logs.
4. Check the last deployment time. Anything deployed in the previous 60 minutes is a suspect.

## Known causes

| Cause | Signal | Action |
| --- | --- | --- |
| Settlement consumer stopped | Queue depth rising, no consumer lag metrics | Page the on-call consumer owner |
| Database failover | `pgbouncer` reconnects, 503s for 30-90 seconds | Wait for failover to complete, then verify |
| Bad release | 503s started within minutes of a deploy | Roll back to the previous release |
| Certificate expiry | TLS handshake errors to the acquirer | Renew the acquirer certificate |

## Restart policy

Restarting `payments-api` drops in-flight payments and must be approved by a human operator.
The agent may gather evidence and draft the restart request, but it must not execute the restart
without an approval recorded against the run.

## Escalation

- 15 minutes without recovery: escalate to the Payments platform lead.
- Any suspected data loss: open a severity-1 incident and notify the finance operations mailbox.

## Post-incident

Write a short timeline in the incident ticket, list the customer impact window, and add any new
signal to this runbook within two working days.
