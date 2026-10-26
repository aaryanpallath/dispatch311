# Resume entry

**Dispatch311 — 311 Duplicate Detection Service** | C#, .NET 10, ASP.NET Core, EF Core, Angular, SQLite, xUnit, GitHub Actions | github.com/aaryanpallath/dispatch311

- Built a 311 intake service in C#/ASP.NET Core with EF Core and an Angular dispatcher UI that merges or flags
  duplicate service requests against nearby open jobs, and closes every merged ticket when the crew finishes.
- Tuned per-type merge rules on 201K real Chicago requests and tested on the next month's 183K: 997 duplicate
  dispatches avoided with 54% fewer wrong merges than a same-address rule, plus 2,062 caught through dispatcher review.
