# Dispatch311

Duplicate detection for a city 311 desk, built as a C#/.NET service with an Angular front end.

When five neighbors report the same broken streetlight, a city can end up sending crews to the same pole five
times. Dispatch311 checks each new service request against the open requests of the same type nearby. It handles
a match in one of two ways:

- **auto-merge:** used for request types where merging was precise on past data. The request is added to the
  existing job and no new crew is sent.
- **suggest:** used for the riskier types. The new request stays its own job, and the dispatcher confirms or
  rejects the suggested match with one click.

The merge rules are not guesses. A replay tool tunes them on one month of real Chicago 311 requests and scores
them on the next month. It scores against the city's own records of which requests were duplicates. The API
loads the resulting `policy.json`, so the service runs exactly the rules that were measured.

![Dispatcher view](docs/screenshot.png)

## Results

Rules were tuned on August 2026 (201,002 requests) and tested on September 2026 (182,600 requests, 7,290 of
them flagged by the city as duplicates). The numbers come from
[`results/replay_results.json`](results/replay_results.json).

| September 2026, test month | Requests flagged | Correct | Wrong | Precision | Recall |
|---|---:|---:|---:|---:|---:|
| **Auto-merge** (10 types) | 1,165 | 997 | 168 | 85.6% | 49.7% |
| Same address + same type rule, on the same 10 types | 1,304 | 936 | 368 | 71.8% | 46.7% |
| **Suggest** (11 types, dispatcher decides) | 3,559 | 2,062 | 1,497 | 57.9% | 67.0% |
| Same address + same type rule, applied to every type | 9,574 | 3,920 | 5,654 | 40.9% | 60.5% |

- **Auto-merge vs. the obvious rule.** The obvious rule merges any open request of the same type at the same
  address. On the auto-merge types, tuned rules made **54% fewer wrong merges (168 vs 368)** and caught 61 more
  real duplicates. That is 997 crew dispatches avoided in the month.
- **The obvious rule across all types fails.** Applied to every type, it would wrongly merge 5,654 requests in a
  month, 59% of everything it merges. Each wrong merge is a real problem that never gets its own crew. Many
  request types, such as rodent baiting and garbage carts, recur at the same address without being duplicates.
- **Overall coverage.** Auto and suggest together cover 21 request types and 3,059 of the 6,480 duplicates that
  had an earlier report to match (47%).
- **Precision dropped from August to September.** Auto-merge types were chosen only if they reached 90%
  precision on August. In September they reached 85.6% as a group. Street Light Out fell from 91.5% to 83.6%, and
  Open Fire Hydrant from 92.7% to 79.2%. Re-tuning monthly, or raising the bar, are the obvious next steps.
- **Replay speed.** The full replay takes 6.7 seconds and 458 MB on a laptop. That covers tuning 42 candidate
  rules for every request type, then replaying both months three times.

Per-type results are in `by_type` in [`results/replay_results.json`](results/replay_results.json). For example:

| Type | Mode | Rule | Test precision | Test recall |
|---|---|---|---:|---:|
| Pothole in Street Complaint | suggest | ≤ 60 m, ≤ 30 days | 57.9% | 56.4% |
| Street Light Out Complaint | auto | same address, ≤ 30 days | 83.6% | 54.4% |
| Open Fire Hydrant Complaint | auto | ≤ 60 m, ≤ 6 h | 79.2% | 67.3% |
| Traffic Signal Out Complaint | suggest | ≤ 30 m, ≤ 6 h | 79.7% | 87.7% |
| Sidewalk Inspection Request | auto | same address, ≤ 30 days | 97.6% | 76.4% |

## How it works

- **`Dispatch311.Core`** (C# library, shared by the API and the replay):
  - `DuplicateMatcher`: a pure function. It takes a new request and the open, unmerged requests of the same type,
    and returns the best match within the type's radius and time window. A match is preferred if it is at the
    same street address (geocodes for one address differ by a few meters), then if it is nearest, then if it is
    most recent.
  - `OpenRequestIndex`: open requests indexed by type and 250 m grid cell, and by normalized address. A check
    only looks at nearby candidates.
  - `Replay`: replays requests in creation order, closing each one when the city closed it. It scores every
    merge against the city's duplicate groups. `Tune` picks a rule for each type from a grid of 7 radii × 6
    windows:
    - **auto:** the highest-recall rule with at least 90% precision;
    - **suggest:** otherwise, the best-F1 rule with at least 50% precision;
    - **left out:** types with fewer than 30 duplicates to learn from.
- **`Dispatch311.Api`** (ASP.NET Core minimal API, EF Core, SQLite):
  - `POST /api/requests` runs the policy;
  - `GET /api/queue` lists open jobs with their duplicate counts;
  - `confirm`, `reject` and `unlink` let a dispatcher override the system;
  - submitting a request is public and rate-limited; the queue, request details and every dispatcher action need
    the dispatcher key;
  - `close` closes a job and every duplicate merged into it, so each reporter's ticket is resolved.
- **`Dispatch311.Replay`** (console app): tunes on one month, tests on the next, and writes `policy.json` and
  `replay_results.json`.
- **`web/`** (Angular 21, signals, standalone components): an intake form, the open-job queue with
  merge-or-keep buttons for suggestions, and a job detail view with unlink.

## Setup and usage

You need the .NET 10 SDK and Node 20.19+ (or 22.12+, 24).

```bash
dotnet test                                   # 26 tests
scripts/fetch_month.sh 2026-08 && scripts/fetch_month.sh 2026-09        # ~45 MB each, into data/
dotnet run -c Release --project src/Dispatch311.Replay -- data/sr_2026-08.csv data/sr_2026-09.csv results

export Dispatch__DispatcherKey="$(openssl rand -hex 16)"                 # dispatcher endpoints refuse calls without it
dotnet run --project src/Dispatch311.Api --urls http://localhost:5080  # loads results/policy.json
cd web && npm ci && npx ng serve                                       # http://localhost:4200, /api proxied to :5080; enter the key in the queue panel
```

## Design decisions

- **Two tiers instead of one threshold.** A wrong merge means a real problem never gets a crew, which is worse
  than a duplicate trip. Automatic merging is therefore limited to types where it was precise. Elsewhere, the
  system does the searching and a person makes the call.
- **Score against the city's groups, not against single flags.** Sometimes the city makes the newer report the
  parent. A merge counts as correct if both requests are in the same city duplicate group, in either order.
- **Replay with closing times.** A request is only a merge target while it was actually open. A naive offline
  join would match against requests the city had already closed.
- **One rule in two places.** The API queries SQLite with a bounding box, and the replay uses the in-memory grid.
  Both then call the same `DuplicateMatcher`, so the API cannot drift from what was measured.
- **One intake at a time.** Twenty simultaneous reports of one streetlight produce one job and nineteen merges.
  A test checks this. It relies on a single service instance; see Limitations.

## Limitations

- **The city's labels are incomplete,** so precision is probably understated. 635 of 1,071 "wrong" pairs (59%)
  where both requests were closed were closed within 10 minutes of each other. That could mean one crew fixed one
  problem the city never linked, or a crew working a whole block. I can't tell which, so all precision figures
  here are against the city's labels only.
- **Potholes, the largest duplicate type, only reach suggest mode.** No rule reached 90% precision, because
  separate potholes on one block look alike in location and type. Better matching would need the request text or
  photos, which this dataset doesn't include.
- Divvy bike parking complaints have many duplicates but no rule reached 50% precision, so they are not checked
  at all.
- The time window grid stops at 30 days, and several types chose that maximum. Longer windows were not tested.
- Two months of one city, and one train/test split. A single instance serializes intake with an in-process lock;
  running several instances would need a database-level lock.
- Dispatcher access uses one shared key sent in the `X-Dispatcher-Key` header, compared in constant time. The
  endpoints fail closed if no key is set. A real deployment would use the city's identity provider (OIDC) with
  per-user accounts and an audit log. Rate limits:
  - each anonymous client address gets 120 requests a minute, and 30 submissions;
  - all anonymous traffic together is capped at 3,000 a minute;
  - requests with the dispatcher key are never limited, so a flood of public traffic cannot lock dispatchers
    out. Behind a reverse proxy, set
  `Dispatch:TrustedProxies` so the real client address is read from `X-Forwarded-For`. The header is ignored
  from anyone else.

## Testing

`dotnet test` runs 26 xUnit tests. `cd web && npx ng test --watch=false` runs 3 Vitest tests. CI runs both on
every push.

- **Core:**
  - haversine distance and address normalization;
  - matcher radius, window, type and ordering rules, and same-address matching beyond the radius or without
    coordinates;
  - grid neighbors across cell edges, and removal;
  - replay scoring on a hand-built scenario, including a parent that closes before a duplicate arrives;
  - warm-up rows not scored;
  - tuning choosing auto vs. suggest vs. left out;
  - policy JSON round trip;
  - CSV quoting, and the Chicago loader.
- **API** (in-process `WebApplicationFactory`, in-memory SQLite, fake clock):
  - auto-merge;
  - closing a job closes its duplicates;
  - requests outside the rule stay separate;
  - suggestion confirm and unlink;
  - confirming against a closed job is refused;
  - address-only matching;
  - validation errors and 404s;
  - dispatcher endpoints refusing calls without the right key, and failing closed with no key configured;
  - intake rate limiting, the per-client and total anonymous caps, and dispatchers staying unaffected;
  - 20 concurrent reports producing exactly one job.
- **Web:** queue and policy rendering, the suggest-confirm flow against a mocked API, and showing validation
  errors.

## Data & licensing

The data is the City of Chicago Data Portal dataset
[311 Service Requests (v6vf-nfxy)](https://data.cityofchicago.org/Service-Requests/311-Service-Requests/v6vf-nfxy),
fetched by `scripts/fetch_month.sh`. Raw data is not committed (`data/` is git-ignored). Only aggregate results
and the tuned policy are in `results/`.

The City of Chicago asks applications built on its data to carry this notice:

> This site provides applications using data that has been modified for use from its original source,
> www.cityofchicago.org, the official website of the City of Chicago. The City of Chicago makes no claims as to
> the content, accuracy, timeliness, or completeness of any of the data provided at this site. The data provided
> at this site is subject to change at any time. It is understood that the data provided at this site is being
> used at one's own risk.

The code is MIT licensed.

## AI assistance disclosure

This project was written with AI assistance (Claude, by Anthropic). Commits carry a `Co-Authored-By` trailer.
Every number in this README comes from running the committed code on the stated data. The measured outputs are in
`results/` (`replay_time.txt` holds the wall time and peak memory of the replay run).
