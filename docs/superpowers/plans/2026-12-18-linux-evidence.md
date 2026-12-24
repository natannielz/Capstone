# Linux Evidence Storage and OCR Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Private evidence storage and the OCR/PDF/image/video helpers run on Ubuntu 24.04 x64 with protection at least as strong as on Windows, without changing Windows behaviour.

**Architecture:** The portable store logic is shared; OS-specific root validation, file opening and file identity sit behind one internal interface with a Windows and a Linux implementation. Helpers are started through a small launcher (`UnitToko.Confine`) that joins a fresh cgroup v2 group created by the parent, sets `RLIMIT_CPU`, `no_new_privs` and a seccomp filter, then `execve`s the helper. Helper scripts, models and protocols are unchanged; only Linux builds of the same pinned versions are added.

**Tech Stack:** .NET 10, P/Invoke to libc, cgroup v2, seccomp-BPF, systemd 255, Python 3.12, tesserocr 2.11.0 / Tesseract 5.5.3, pypdfium2 5.13.0, Pillow 12.3.0, Magick.NET 14.17.2, ffmpeg n9.0 LGPL.

**Spec:** `docs/superpowers/specs/2026-12-18-linux-evidence-design.md`

## Global Constraints

- Windows code paths and every existing test stay as they are. Do not edit, weaken, rename or delete an existing test or its assertions. Moving shared code out of a `Windows*` class is allowed only when the existing Windows tests pass unchanged.
- Never loosen a check to make something pass. Every failure is fail-closed with a `storage_*` / `decoder_*` / `ocr_*` reason, as on Windows.
- Pins: Tesseract 5.5.3, tesserocr 2.11.0, models `ind+eng` (same files and hashes as Windows), pypdfium2 5.13.0, Pillow 12.3.0, Magick.NET 14.17.2. No distro package may stand in for a pinned component.
- Linux wheel hashes: tesserocr `0810b5deeb7e52c6737d3995ced25e0108184c132661ea86167a2d0e244e98d1` (built by `.github/workflows/linux-ocr-wheel.yml` run 50252084990 against Tesseract 5.5.3; the PyPI wheel bundles 5.5.1 and is not used), cysignals 1.12.6 `26a79edceeee7d74609b0cc73b4c3d93301e488dca28b166b3667049a2ee559c` (tesserocr's one runtime dependency on Linux), Python `cpython-3.12.16+20261215-x86_64-unknown-linux-gnu-install_only.tar.gz` `bcf13b51a5db1de95ae4e72498c0d46f14dd79a7fee55b58cb7f4166687b9093`; from PyPI: pypdfium2 `81df25c1ab4c13ff773102d3cbea1967511d079123b067fc077bd0c4d57d91d8`, Pillow `78cb2c6865a35ab8ff8b75fd122f6033b92a62c82801110e48ddd6c936a45d91`.
- No new NuGet package and no schema change. The only new project is `backend/src/UnitToko.Confine`.
- The 60 s transaction limit is never raised.
- Subtract first: before adding code, check whether removing, simplifying or reusing existing code does the job. Report what was removed or reused.
- Every finished task leaves its test output in `tmp/evidence/linux-evidence/<task>/` (test data only).
- No attribution lines or mention of AI in commits, code, comments or docs. Commit messages in English. Stage explicit paths only.
- Windows tests: `pwsh -NoProfile -File tmp/website-ready/wt-test.ps1 -Root <checkout> -Name <label> [-Build] -Filter "FullyQualifiedName~<ExactClassName>"`, exact class names, one small batch at a time.
- Linux tests: `tmp/linux-evidence/vps-test.sh <ExactClassName>` (copies the checkout to the VPS test directory and runs `dotnet test` there inside a delegated cgroup as the unprivileged test account).

## Review Focus

1. A symlink swapped in for a path component between validation and open: the open must still fail (`O_NOFOLLOW` on the leaf plus `fstat` after open), not follow it.
2. A helper that forks, opens an `AF_INET` socket or uses `io_uring`: must get `EPERM`/`ENOSYS`, and the job must end as `decoder_error`, never hang.
3. A helper killed by the memory limit: the parent reports a failure status within the deadline and removes the cgroup; no stale cgroup directories accumulate.
4. The service started outside a delegated cgroup (operator runs it by hand): helpers must be unavailable, not run unconfined.
5. Evidence written on Windows config names (`Evidence:PrivateWindows`) keeps working on Windows; the same key on Linux with a non-empty `TrustedOperatorSids` is rejected at startup.

---

### Task 1: Linux private storage root and shared store (Opus)

**Files:**
- Create: `backend/src/UnitToko.Platform/Storage/IPrivateStorageRoot.cs`, `LinuxPrivateStorageRoot.cs`, `LinuxNative.cs` (libc P/Invoke: `open`, `fstat`/`statx`, `lstat`, `fsync`, `flock`, `geteuid`)
- Modify: `WindowsLocalEvidenceStore.cs` → rename to `LocalEvidenceStore.cs` (shared logic), `WindowsPrivateStorageRoot.cs` (implements the interface, behaviour unchanged), `VerifiedOriginalHandle.cs`, `LocalPrivateEvidenceStore.cs`
- Test: `backend/tests/UnitToko.Tests/Documents/LinuxPrivateEvidenceStorageTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  internal interface IPrivateStorageRoot {
      string Path { get; }
      void Validate();                         // whole ancestry, throws StorageUnavailableException
      bool ValidateLeaf(string path);          // false when absent
      void ValidateFile(FileStream file);      // on the open handle
      FileStream Open(string path, FileMode mode, FileAccess access, bool shareRead, int bufferBytes);
      bool IsCollision(IOException exception);
      void FlushDirectory();                   // no-op on Windows
  }
  ```
  `VerifiedNativeOriginalHandle.FileStamp` gains a Linux reader: device, inode, length from `fstat`; rejects non-regular files and length 0. `NativeInputLease` on Linux exposes `string ChildInputPath` = `/proc/<pid>/fd/<n>` of a read-only reopen (`open("/proc/self/fd/N", O_RDONLY|O_CLOEXEC)`), never an inheritable descriptor.
  `LocalPrivateEvidenceStore.TryOpen(root, storeId, trustedOperatorSids)` returns a working store on Linux; a non-empty `trustedOperatorSids` on Linux → `storage_operator_unsupported`.
- Linux root rules (reasons in brackets): absolute, no `.`/`..` segments (`storage_root_invalid`); mount fs type from `/proc/self/mountinfo` is `ext4` or `xfs` (`storage_filesystem_unsupported`); each component from `/` down is a real directory via `lstat`, owned by uid 0 or the effective uid, without group/other write bits (`storage_namespace_unsafe` for links/non-dirs, `storage_acl_unsafe` for owner/mode); the root itself is owned by the effective uid with mode exactly `0700` (`storage_acl_unsafe`); files are opened with `O_NOFOLLOW|O_CLOEXEC`, created with `O_CREAT|O_EXCL` mode `0600`, then `fstat` must show a regular file, owner = effective uid, mode `0600`, `st_nlink == 1` (`storage_acl_unsafe` / `storage_namespace_unsafe`); `flock` `LOCK_EX|LOCK_NB` (or `LOCK_SH` when `shareRead`), failure → collision-free `IOException`; `FlushDirectory` fsyncs the root after each create.

- [ ] **Step 1:** Write `LinuxPrivateEvidenceStorageTests` (gated by a new `[LinuxStorageFact]` that skips off Linux), mirroring the cases in `PrivateEvidenceStorageTests` one for one: stage → publish → inspect → open round trip; existing attempt; integrity mismatch; budget and deadline; plus Linux-specific rejections: symlinked root, symlinked ancestor, symlinked leaf, hard-linked leaf (`nlink 2`), root mode `0750`, file mode `0644`, world-writable ancestor, root on tmpfs (`/dev/shm`), relative path, non-empty operator list. Each asserts the exact reason string above.
- [ ] **Step 2:** Run on Linux; expect all to fail with `storage_platform_unsupported`.
- [ ] **Step 3:** Extract the interface, move Windows specifics behind it, implement the Linux root and stamp.
- [ ] **Step 4:** Linux: `LinuxPrivateEvidenceStorageTests` green. Windows: `PrivateEvidenceStorageTests` and `PrivateEvidenceStorageAvailabilityTests` green, unchanged.
- [ ] **Step 5:** Commit.

### Task 2: Launcher and Linux bounded process (Opus)

**Files:**
- Create: `backend/src/UnitToko.Confine/` (`UnitToko.Confine.csproj`, `Program.cs`, `Seccomp.cs`), `backend/src/UnitToko.Platform/DocumentProcessing/LinuxBoundedProcess.cs`, `BoundedProcess.cs` (one dispatch point per OS)
- Modify: `backend/UnitToko.slnx`; callers of `WindowsBoundedProcess.RunAsync` switch to `BoundedProcess.RunAsync` (same parameters and `BoundedProcessResult`)
- Test: `backend/tests/UnitToko.Tests/Documents/LinuxBoundedProcessTests.cs`

**Interfaces:**
- Consumes: `NativeInputLease.ChildInputPath`, `RequireUnchanged()` from Task 1.
- Produces: `BoundedProcess.RunAsync(...)` with both existing overload shapes; on Linux an extra required option record `LinuxConfinementOptions(string DotnetExecutable, string LauncherPath, IReadOnlyList<OcrFilePin> Files)` carried by the existing decoder/engine option records (hash-checked before each run like other pins).
- Launcher contract: `dotnet UnitToko.Confine.dll <cgroupDir> <cpuSeconds> <stdinPath|-> <executable> <args…>`. Order: write `0` to `<cgroupDir>/cgroup.procs`; when `stdinPath` is given, open it `O_RDONLY` and `dup2` to fd 0; close every fd above 2; `setrlimit(RLIMIT_CPU)`; `prctl(PR_SET_NO_NEW_PRIVS)`; install the seccomp filter with `SECCOMP_FILTER_FLAG_TSYNC`; `execve` with exactly the environment the parent passed. Any failure exits 126 before the helper runs.
- Seccomp filter (x86_64 only; other arch or the x32 bit → kill): `fork`, `vfork` → `EPERM`; `clone` without `CLONE_THREAD` → `EPERM`; `clone3` → `ENOSYS`; `socket` with domain ≠ `AF_UNIX` → `EPERM`; `io_uring_setup`, `ptrace`, `process_vm_readv`, `process_vm_writev` → `EPERM`; everything else allowed.
- Parent: finds its own cgroup from `/proc/self/cgroup`; requires a delegated parent directory it can write (otherwise `decoder_error`, never an unconfined run); creates sibling `helper-<guid>` with `memory.max = memoryBytes`, `memory.swap.max = 0`, `pids.max = 64`; wall deadline and every exit path write `1` to `cgroup.kill`, wait for `cgroup.procs` to empty, then `rmdir`; `PeakJobMemoryBytes` from `memory.peak`. Child environment: `PATH=/usr/bin:/bin`, `DOTNET_ROOT`, the three `DOTNET_*` values used on Windows, `OMP_THREAD_LIMIT=1`, `LC_ALL=C.UTF-8`; nothing else.
- Result statuses identical to Windows: `exited`, `decode_timeout`, `invalid_media`, `decoder_error`.

- [ ] **Step 1:** Write `LinuxBoundedProcessTests` (new `[LinuxConfinementFact]`: Linux, delegated cgroup, `UNITTOKO_CONFINE_DOTNET`, `UNITTOKO_CONFINE_LAUNCHER`), using the pinned Python as the child with inline `-c` scripts: echo stdin → `exited`, hash and length correct; input over the limit → `invalid_media`; output over the envelope → `decoder_error`; `while True: pass` with 1 s CPU → not `exited` with code 0, inside the deadline; allocate 2× the memory limit → failure, cgroup removed; `os.fork()` → child reports `PermissionError`; `socket.socket(AF_INET)` → `PermissionError`; `socket.socket(AF_UNIX)` → allowed; sleep past the wall deadline → `decode_timeout`, cgroup removed; verified-handle overload: child reads and seeks stdin, sees the full original; parent not in a delegated cgroup → `decoder_error`; a tampered launcher hash → `decoder_error`.
- [ ] **Step 2:** Run on Linux; expect compile failure/`decoder_error`.
- [ ] **Step 3:** Implement launcher, filter and `LinuxBoundedProcess`; add `BoundedProcess` dispatch.
- [ ] **Step 4:** Linux: `LinuxBoundedProcessTests` green. Windows: `ImageDecoderTests`, `LocalOcrTests` green, unchanged.
- [ ] **Step 5:** Commit.

### Task 3: Helpers on Linux (Sonnet)

**Files:**
- Modify: `backend/src/UnitToko.ImageDecoder/` (`UnitToko.ImageDecoder.csproj`: add `linux-x64` runtime identifier and native `Magick.Native-Q8-x64.dll.so`; `ProcessConfinement.cs`, `StrictImageDecoder.cs`, `Program.cs`), `backend/src/UnitToko.Platform/DocumentProcessing/` (`ImageDecoder.cs`, `WindowsLocalOcrEngine.cs`, `WindowsPdfRaster.cs`, `PdfRasterProtocol.cs`, `PdfDocumentOcrPins.cs`, `VideoDecoder.cs`, the eight `*Runtime.cs`/`*Processor.cs` guards, `PdfDocumentOcr.cs`), `backend/document-processing/pdf_preprocess.py`, `pdf-parser-candidate.json`, `tesseract-candidate.json`
- Test: `backend/tests/UnitToko.Tests/Documents/LinuxImageDecoderTests.cs`, `LinuxLocalOcrTests.cs`, `LinuxPdfRasterTests.cs`, `LinuxVideoDecoderTests.cs`

**Interfaces:**
- Consumes: `BoundedProcess.RunAsync`, `LinuxConfinementOptions` (Task 2); Linux store (Task 1).
- Decisions: file-name requirements become per-OS (`dotnet.exe`/`dotnet`, `python.exe`/`python3.12`, `ffmpeg.exe`/`ffmpeg`, `ffprobe.exe`/`ffprobe`); Linux Python runtime pins are the interpreter, `libpython3.12.so.1.0` and the stdlib walk the Windows code already does, minus the Windows DLL names. `PdfRasterProtocol` wheel hash becomes one constant per OS (`47dcca2a…cedb` on Windows, `81df25c1…91d8` on Linux) and `pdf_preprocess.py` accepts exactly those two, selected by `sys.platform`. The bootstrap's reparse check uses `st_file_attributes` on Windows and `stat.S_ISLNK(os.lstat(...))` on Linux. Image decoder self-check on Linux: own cgroup has finite `memory.max` ≤ 1 GiB and finite `pids.max`, `/proc/self/status` shows `NoNewPrivs: 1` and `Seccomp: 2`, `RLIMIT_CPU` ≤ 60 s; otherwise it throws as on Windows. Type and file names keep their `Windows` prefix unless a rename is free (no test or config reference).
- The Tesseract version inside the Linux tesserocr wheel must report 5.5.3 through the existing `local_ocr.py` check. If it does not, stop and report; do not change the check.

- [ ] **Step 1:** Write the four Linux test classes mirroring `ImageDecoderTests`, `LocalOcrTests`, `WindowsPdfRasterTests`, `VideoDecoderTests` case for case, with the same fixtures and expected outputs, gated on Linux and the same `UNITTOKO_*` variables.
- [ ] **Step 2:** Run on Linux; expect `decoder_unavailable` / `ocr_unavailable` / `pdf_raster_unavailable`.
- [ ] **Step 3:** Implement the per-OS branches and widen the guards.
- [ ] **Step 4:** Linux: the four classes green. Windows: `ImageDecoderTests`, `LocalOcrTests`, `WindowsPdfRasterTests`, `VideoDecoderTests`, `PdfDocumentOcrTests` green, unchanged.
- [ ] **Step 5:** Commit.

### Task 4: Configuration, health, deployment tooling, CI (Sonnet)

**Files:**
- Modify: `backend/src/UnitToko.Api/Program.cs`, `backend/src/UnitToko.Worker/Program.cs`, `Worker/PdfEvidenceWorkerConfiguration.cs`, `Worker/PdfDocumentOcrWorkerConfiguration.cs`, `backend/src/UnitToko.Platform/Operations/OperatorDependencies.cs`, `backend/tests/unit-test-filter.py`, `.github/workflows/quality.yml`
- Create: `backend/tools/UnitToko.Deployment/linux/` — `publish.sh`, `provision-assets.sh`, `assets.json` (URL, size and SHA-256 of every pinned download), `unittoko-api.service`, `unittoko-worker.service`, `unittoko.env.example`, `preflight.sh`
- Test: `backend/tests/UnitToko.Tests/Operations/EvidenceSectionNameTests.cs`

**Interfaces:**
- One helper `EvidenceSections.Private(IConfiguration)` / `.PrivateVideo(...)`: returns `Evidence:Private` (`Evidence:PrivateVideo`) when present, else the old `Evidence:PrivateWindows` (`Evidence:PrivateVideoWindows`) on Windows only; both present → startup error; old name on Linux → startup error. All seven read sites use it.
- Units: own account `unittoko`, `Type=exec`, `Delegate=memory pids`, `DelegateSubgroup=app`, `NoNewPrivileges=yes`, `ProtectSystem=strict`, `ProtectHome=yes`, `PrivateTmp=yes`, `ReadWritePaths=` the evidence and key directories only, `EnvironmentFile=/etc/unittoko/unittoko.env` (mode `0600`, root-owned). API listens on `127.0.0.1` only.
- `provision-assets.sh`: downloads each entry of `assets.json`, verifies size and SHA-256 before unpacking, installs without dependency resolution or compilation, writes no `.pyc`, prints the resulting `Evidence__*__Files__N` hash lines. Refuses any mismatch.
- `preflight.sh`: the Linux counterpart of `Test-WindowsDeployment.ps1` (x64, cgroup v2 with memory+pids, runtime ≥ 10.0.16, store roots pass the Task 1 rules, every configured pin matches).
- CI: `unit-test-filter.py` gets an explicit allow-list entry for `LinuxPrivateEvidenceStorageTests`; no existing class leaves the selection. A manual-dispatch job runs the helper classes after `provision-assets.sh`.

- [ ] **Step 1:** Write `EvidenceSectionNameTests` for the five outcomes above.
- [ ] **Step 2:** Run; expect failure.
- [ ] **Step 3:** Implement the helper and the read sites; health check uses the Linux engine/store; write the tooling.
- [ ] **Step 4:** `EvidenceSectionNameTests`, `OperatorHealthTests` green on Windows; `shellcheck` clean on the three scripts; `provision-assets.sh` run on the VPS test directory reproduces the pinned hashes.
- [ ] **Step 5:** Commit.

### Task 5: End-to-end proof on Linux, review, docs, PR (main session)

- [ ] **Step 1:** On Linux with Mongo available: `EvidenceValidationTests`, `EvidenceImageRevalidationTests`, `PdfEvidenceAdmissionTests`, `SupplierDocumentOcrProcessorTests` (or Linux counterparts where they are Windows-gated) for payment proof, catalog photo, goods-receipt proof and OCR upload/download. Output to `tmp/evidence/linux-evidence/`.
- [ ] **Step 2:** One read-only Opus review of the branch against the spec: correctness and security only.
- [ ] **Step 3:** Fix real findings once; rerun the affected checks.
- [ ] **Step 4:** Update `README.md` (Indonesian), `docs/runbooks/private-evidence-storage.md`, `local-document-processing.md`, `document-processing.md`, `release1-deployment.md`; add `docs/runbooks/linux-deployment.md`.
- [ ] **Step 5:** Merge `staging` in, run the CI checks locally, push, open the PR into `staging`.

### Task 6: Deploy to the VPS (main session, each install asked first)

- [ ] Login (owner request, 18 Dec): one first owner/admin account only the owner can use; everyone else gets a role from the owner through the existing access screens. Check `docs/runbooks/identity-hosting.md` and the existing identity administration for an official first-admin path before adding code. The owner has not chosen a login provider: explain the options briefly and ask. The owner creates the tenant and enters secrets on the server; never weaken MFA or the different-person approval rules without asking.
- [ ] Runtime ≥ 10.0.16, MongoDB single-node replica set on localhost, ClamAV, account `unittoko`, assets, units, new Caddy site; mock data only; proof up to the health page and guest page until the Auth0 tenant exists.
