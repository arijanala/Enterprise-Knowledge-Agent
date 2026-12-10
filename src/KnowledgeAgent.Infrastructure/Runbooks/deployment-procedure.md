# Deployment procedure

Applies to all services deployed from the `platform` repository.

## Preconditions

1. The change has an approved change ticket. Deployments without a ticket are rejected by the
   release pipeline.
2. The build is green on `main` and the image digest is pinned in the release manifest.
3. A rollback plan exists and names the previous image digest.

## Steps

1. Announce the deployment in `#platform-releases` with the ticket number and the target
   environment.
2. Apply database migrations first, in a backward-compatible way. Never drop a column in the same
   release that stops writing to it.
3. Deploy to staging and wait for the smoke suite to pass.
4. Deploy to production one instance at a time and watch error rate and latency for five minutes
   after each instance.
5. Close the change ticket with the deployed digest and the observation window.

## Rollback

Roll back by redeploying the previous image digest. Do not roll back migrations during an incident;
prefer a forward fix or a feature flag that restores the previous behaviour.

## Freeze windows

- No production deployments on Fridays after 14:00 local time.
- No deployments during the month-end finance close.
