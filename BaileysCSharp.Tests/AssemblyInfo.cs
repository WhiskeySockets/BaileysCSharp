// Every test is self-contained (in-memory stores or a private temp dir), so the whole assembly runs in parallel.
[assembly: Parallelizable(ParallelScope.All)]
