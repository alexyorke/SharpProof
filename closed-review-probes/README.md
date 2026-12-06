# Closed-lineage review probes

Backup of the untracked review and probe tests from the closed #553/#554 method-group and lambda work. They were copied from the dirty worktrees that were removed or kept on 2026-12-05. The original files are also in `saved/worktree-files-2026-12-05` (commit 8727cb9f0).

- Nothing here is built or run. The files sit outside `src/` and `tests/`, and they were written against older bases, so expect them to need changes before they compile or pass on master.
- Each file is named `<original name>-<first 7 characters of its git blob id>.cs`. Identical files from several worktrees are stored once.
- Excluded: the `tracked.patch` diffs (uncommitted implementations of the closed designs, which remain in the saved branch) and `PreludeCacheScratchProbeTests.cs` (a scratch probe).
- Do not merge or revive these into master. The audit plan keeps #553/#554 as reference only.
