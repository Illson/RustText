# Directory search validation (#162), 2026-11-30

The bounded candidate works within its declared laboratory contract, but this implementation is slower and allocates substantially more than direct recursive ripgrep. It is not a performance adoption candidate. The useful result is a tested streaming/invalidation contract and a pinned differential reference. Application UI integration remains unverified.

## Method and scope

Frozen Native AOT Windows AMD64 executable SHA256 `4108CC5072FCD9B30076BC27901600B57BE5122F8C9AF6446FF77900E15B43B7`; PE32+ with CLR directory RVA/size zero. Source checkpoint: `69c5cda102654264aa132f06a49c0e9c3d94e31a`, based on audit checkpoint `6c304f3a10b5ee5bd6f157b92b97f970a57030b9`. ripgrep 15.1.0 (rev af60c2de9d), SHA256 `DECDD4992F3F1B9A5EF9898F1B40AB16886D579D6516B4EFD3D5EAA19364E408`. The metadata records actual source-file hashes, Windows version and CPU identity (16 logical processors).

Two series of six alternating AB/BA pairs per scenario: **144 complete measurements plus 24 cancellation measurements**. Each observation uses a fresh executable process. Binary, source and corpus bytes stayed fixed. The coordinator excluded other builds/tests/benchmarks throughout this slot. Own executable startup is outside the stopwatch; spawning the owned rg child is inside it. CPU counters are coarse for short runs (15.625ms increments and occasional zero), so zero is not proof of zero CPU work. Process peak working set includes startup; the combined-private metric is a 5ms sampled peak and can miss shorter peaks.

This is an **end-to-end recursive search** comparison. The candidate starts `rg --files --null`, streams paths through a bounded channel, and matches content in four C# workers using product encoding/matcher/digest helpers. The reference performs recursive `rg --json` with ripgrep's default worker choice and a C# incremental result collector. Neither receives a precomputed file list. Results therefore do not isolate traversal, matching engine, worker count, file witnessing or JSON conversion costs. Native traversal is reused, not reimplemented; there is no shipping dependency change.

The small corpora contain 1,000/100,000 files with one match per file and 26 source bytes per file. The large corpus contains three files with 1/8/40MiB of 1,024-byte lines followed by one match each. Patterns are case-sensitive literal `needle` and compatible single-line ASCII regex `needle[0-9]{6}`. The small functional fixture separately covers Unicode prefixes and encoding/range conversion. Regex dialect equivalence beyond the tested subset is not claimed.

OS caches were not flushed. The very first 100,000-file candidate observation took **108,873.989ms**; subsequent observations took about 5,772–6,774ms. The cause of that first-observation outlier was not established. It is preserved in raw data and included in all six-pair calculations; this is not a controlled cold-disk experiment. The second process series repeats the scenario on the same corpus and uncontrolled OS cache.

## Timing results

Values are series 0 / series 1 medians. Full ratios are medians of each paired candidate/reference ratio (six pairs per series), not ratios of the displayed medians. A value above 1 is slower.

| Corpus / pattern | First batch, candidate ms | First batch, rg ms | Full, candidate ms | Full, rg ms | Paired full ratio |
|---|---:|---:|---:|---:|---:|
| 1,000 / literal | 24.28 / 24.84 | 22.26 / 21.98 | 93.98 / 91.17 | 79.13 / 73.97 | 1.16 / 1.21 |
| 1,000 / regex | 24.18 / 24.56 | 22.43 / 22.29 | 89.04 / 90.00 | 75.82 / 74.02 | 1.17 / 1.20 |
| 100,000 / literal | 27.77 / 26.42 | 27.06 / 23.45 | 6,274.39 / 6,359.61 | 2,364.82 / 2,388.54 | 2.58 / 2.61 |
| 100,000 / regex | 27.80 / 28.30 | 65.76 / 22.81 | 6,243.74 / 6,096.50 | 2,462.65 / 2,182.21 | 2.59 / 2.72 |
| 3 large / literal | 34.19 / 31.58 | 21.95 / 21.74 | 218.32 / 211.44 | 33.26 / 33.13 | 6.66 / 6.46 |
| 3 large / regex | 33.26 / 31.32 | 21.37 / 21.04 | 221.01 / 211.23 | 32.41 / 32.34 | 6.65 / 6.56 |

The isolated first-batch advantage for 100,000-file regex in series 0 did not repeat. This provides no reliable first-result speed claim for the candidate. Completion regressed in all six scenarios in both series.

## Resources and cancellation

These are median ranges across both process series and both patterns. CPU includes own+owned-child counters. Allocation is **managed allocation in the collector/candidate process**, not rg allocation or live memory. Read transfers include cached source reads, extra witness reads, and pipe traffic; they are not physical disk traffic. The reference's JSON stdout accounts for much of its read-transfer count, so the numbers cannot prove storage efficiency.

| Corpus | Sampled combined private MiB candidate / rg | Managed allocated MiB candidate / rg | CPU ms candidate / rg | Read transfers MiB candidate / rg |
|---|---:|---:|---:|---:|
| 1,000 | 55.29–58.98 / 11.92–12.01 | 62.43–62.47 / 2.97–2.99 | 23.44–31.25 / 0–15.63 | 0.10 / 0.54–0.55 |
| 100,000 | 91.44–91.88 / 61.56–61.95 | 6,233.87–6,236.98 / 263.28–265.94 | 2,515.62–2,664.06 / 1,609.38–2,328.13 | 9.54 / 53.98–54.55 |
| 3 large | 54.38–54.63 / 8.92–9.13 | 103.28–103.60 / 0.07 | 125–179.69 / 0 | 49.11 / 49.00 |

The candidate's C# path/event capacities stayed <=64 and retained hits <=1,000 while processing all 100,000 matches. The storage contract is bounded; the measured combined process memory still grew with the corpus and includes rg's own traversal. A strict total process-memory ceiling is not established. Fresh per-file readers/buffers and per-line strings make cumulative allocation especially expensive for small files; the experiment does not attribute the entire regression to any single component.

Cancellation is scheduled 20ms after the first published hit. All 24 archived runs observed cancellation and reaped the owned child. Their reported interval starts inside a token callback (possibly after child termination has begun) and ends after collecting counters and printing results. The archived medians and ranges are **not request-to-return latency** and cannot be converted: the raw records lack both boundary timestamps. The corrected probe measures from immediately before `Cancel()` to immediately after awaiting `SearchAsync`, excluding counters and output. Neither metric measures Avalonia dispatcher responsiveness.

The corrected cancellation series used Windows x64, Release Native AOT EXE SHA-256
`8B666B04EC324C8B279C662AED69AAD52B3C6BDA8CC933A173B917806B1CEB6F`,
the same pinned rg 15.1.0, and a synthetic corpus of 100,000 short files. There
were two series of six alternating pairs, one process per observation. All 24
observations returned `Canceled=True`. Only the cancellation series was repeated.

| Series | Pipeline median (min–max), ms | rg median (min–max), ms |
|---|---:|---:|
| 1 | 48.851 (40.190–62.229) | 50.152 (47.733–63.030) |
| 2 | 43.312 (35.277–44.969) | 52.642 (49.455–70.249) |

## Correctness evidence and open criteria

The final native functional fixture passed **40 checks** after the verification-only fixes described below. It verifies nested `.gitignore`/`.ignore` precedence, directory negation limits, escaped patterns, anchored rules, hidden files and user globs against both pinned rg and an independent expected path set; UTF8 with/without BOM, UTF16 LE/BE, explicit CP1251, strict invalid UTF8 handling; canonical CR/LF/CRLF logical lines and UTF16 ranges; decoded NUL binary exclusion, including retraction after an earlier hit; sharing denial and actual ACL ReadData denial; deletion, same-size/time replacement, append/truncation; selected-line revalidation; oversized-line skip/resume, dense-result caps, cancellation and a real junction cycle with no following. Error cases now require the specific relative path, and rotation/append require that path's invalidation callback. ACL and junction fixtures were restored/removed in finally.

Post-run audit found two verification-fixture defects in the earlier 38-check executable: the strict-invalid-UTF8 CP1251 fixture remained in the later shared root, and restoring an unmodified `FileSecurity` object did not persist the original ACL. Generic Partial/errors assertions could therefore pass because of unrelated known failures. The test-only correction deletes the isolated CP fixture immediately, restores the ACL through its saved binary descriptor, checks clean baselines after both cases, and requires path-specific error/invalidation evidence. The first stronger run exposed the lingering ACL error; the final managed and Native AOT 40-check runs passed, including restored access and exactly one named error per controlled denial/deletion/truncation. All affected ACLs belonged to synthetic task fixtures, which were deleted in finally.

The **post-measurement correctness-only executable** is separately identified: SHA256 `F0EDD2F90F57B35FE650E9EF93EB06DBA0FE2094023269BAB3979C026B675998`, again genuine AMD64 Native AOT; `Program.cs` SHA256 `6E5E6BD46EB9D26F421E03FC3ED9C90405E4338281879BFACE80EFBD90E56C83`. The timed `4108...` executable was preserved unchanged. `DirectoryPipeline.cs`, `RipgrepReference.cs` and `Resources.cs` hashes were checked against measured metadata and remained identical; only `Verify` changed, with `Measure` unchanged. Timing series were not rerun. The final verification ran alongside ordinary builds; its incidental cancellation print is functional evidence only. The build emits two inherited Avalonia Win32 ILC diagnostics for unused composition interop methods; none is called by this console fixture.

Every complete performance pair matched total count and two order-independent fingerprints of path/logical line/start/length. Known totals were checked independently (1,000 / 100,000 / 3). No complete record had Partial/errors; no cancellation failed. Small-fixture differential checks compare every canonical hit rather than a fingerprint. Application searches and hotkeys were unchanged.

The review build passed 43 checks in both managed and Native AOT runs. The added
checks compare the complete hit list with and without a trailing separator,
revalidate a fixture hit relative to the drive root, and reject a path escaping
the selected subdirectory.

Remaining limits: the first/last-byte+metadata witness is not an immutable snapshot protocol and can miss adversarial same-length/same-mtime interior edits; selected-line digest validation remains required. Full-file regex/multiline behavior, arbitrary regex dialect equivalence, global/ancestor ignore settings, a standalone managed ignore engine, physical I/O, total native allocation, and interactive Avalonia navigation/render responsiveness are outside this validated contract. The rg JSON reader is used only with bounded short benchmark lines; it is not a bounded parser for arbitrary huge JSON records. These results do not close all application integration criteria of #162.

## Artifacts

- Raw: [20261130-144401.jsonl](results/20261130-144401.jsonl), SHA256 `2A6D7CC044380077055DECBDB7112A238EC282CED8973E6D57834150618786AA`.
- Derived per-series medians: [summary](results/20261130-144401-summary.json); paired ratios and ranges: [ratios](results/20261130-144401-ratios.json).
- Post-measurement, isolated native correctness output and helper-hash checks: [20261130-correctness.txt](results/20261130-correctness.txt).
- Raw `Cells` indices: 0 tag, 1 variant, 2 first ms, 3 full ms, 4 managed allocated bytes, 5 own private bytes at completion, 6 own peak working-set bytes, 7 own CPU ms, 8 matches, 9 sum fingerprint, 10 xor fingerprint, 11 files, 12 logical source bytes, 13 observed path queue, 14 observed event queue, 15 retained hits, 16 Partial, 17 errors. `Resources` contains separate own/child CPU, read/write transfers, process peak working sets and observed combined private memory. Cancellation raw records retain the executable's original output lines.
