# Gameplay statistics

Settings → Gameplay → Share gameplay stats starts enabled for an installation.
It is stored in PlayerPrefs, outside all three save slots. Switching off clears
the memory queue, aborts any pending request and removes the local random ID,
activity dates and progress markers. Switching back on creates a new ID.
The switch only affects this feature. It leaves diagnostics, saves and local
Statistics alone. A random installation ID is pseudonymous and allows return
measurement. It cannot establish a count of individual people.

## Before release

- Deploy the reviewed BlindsidedGames Pages function at
  `/api/echoes/analytics` with the separate `ECHOES_ANALYTICS` binding to
  `echoes_gameplay_events`. Confirm a disposable test batch reaches a test
  dataset and no Echoes events appear in IDS. Check that request logging does
  not capture bodies. Check the Cloudflare configuration and access controls.
- Verify the [published privacy page source](../archive/website/privacy.html)
  and in-game wording against the release. Merging that file to main triggers
  the website workflow. Review any region-specific disclosure requirements.
- In [Google Play Data safety](https://support.google.com/googleplay/android-developer/answer/10787469?hl=en)
  review App activity → App interactions and Device or other IDs for Analytics.
  Include the installation ID. Recheck collection, sharing and optionality
  against the final flow, including first-launch traffic before Settings opens.
- In [Apple App Privacy](https://developer.apple.com/app-store/app-privacy-details/)
  review Usage Data → Product Interaction for Analytics, identifier classification
  for the installation ID, and linkage. Check existing diagnostics separately
  on both stores. Do not infer an exemption from the absence of names.
- Verify on the pinned editor and on each release platform with disposable saves.
  Check fresh and old slots, switching slots, first launch offline, opt-out,
  relaunch, resume, repeated quests, an interrupted settlement and re-enabling.
  Inspect outbound requests. Update both declarations before player rollout.

## Contract v1

Only release players post HTTPS JSON. Editor tests can capture an in-memory
batch. Development builds do not send. Delivery is best effort, up to 12 points
and 8 KiB per request, with a 48-point queue in memory. No retries or disk
spool. Lost events and opt-outs can bias the estimates. The receiver validates
the entire batch against allowed keys and dimensions before writing. It does
not authenticate players. Never use these counts for entitlements or rewards.

Cloudflare [retains events for three months](https://developers.cloudflare.com/analytics/analytics-engine/limits/).
The sampling index is the event kind. Blobs 1–8 hold kind, platform, version,
installation ID, subject, action, cohort and mode. Doubles 1 and 2 hold played
seconds and observed outings on this save. Additional doubles start at 3.

| Kind | Subject and action | Additional values in order |
| --- | --- | --- |
| daily | install, active | UTC days since first observation |
| first | milestone, orientation | none |
| quest | authored key, stage | elapsed play seconds, outings since previous stage, previous stage number |
| run | map, outcome | starting distance, ending distance, base cap at start, kills, tasks, foreground seconds, estimated seconds, Echo kills, Echo tasks, base resources, scaling, start type, duration |
| outing | town, bonus | return bonus quantity |
| background | map, committed | away seconds, Fields allowance, samples, estimated seconds, distance, reaps, deaths, tasks, kills, resources |

Quest stages are available (1), accepted when required (2), ready (3), eligible
in town (4) and completed (5). Only new quest records enter the funnel. A
repeat readiness change cannot duplicate a milestone. Fresh-save milestones
require an observed fresh creation. Existing and imported saves are grouped.
A first equip measures equipment use, without assuming a positive stat gain.
A departure begins an outing. A repeat starts another run in the same outing.
Scaling is distance (0) or kills (1). Start type is departure (0), repeat (1)
or resume (2). Resumes have unknown starting cap, encoded as zero. Runs can
cover previously estimated work. Filter mixed and restored runs out of
foreground comparisons. Never sum settlement yield with mixed-run yield.
A zero-distance attempt is still an attempt. Reaping takes precedence over death.

## Local report

Run `python scripts/echoes-analytics.py --demo` for a labelled synthetic preview,
or `--sql` to inspect the aggregate queries. After deployment, provide
`CLOUDFLARE_ACCOUNT_ID` and a read-only `CLOUDFLARE_API_TOKEN` in the environment
and use `--live --days 28`. Optional filters are `--platform` and `--version`.
The default output is `Artifacts/AnalyticsChecks/report.html`. No installation IDs
are requested by the report. Counts use the sampling interval. Return rates
only use complete UTC cohorts with an observed first day in the query window.
They measure first observation of this feature, which can occur on an old save.
Stage times reflect completed transitions and omit players still waiting.
Milestone counts in a time window are not cohort conversion rates.
