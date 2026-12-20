<!-- markdownlint-disable-file -->
# Refinement Review: Run host-owned tool handlers only in the executor container

## Executive Summary

* Assessment: The confinement criterion was not met by PR #52. `bash` could write outside `/workspace` because the executor root overlay is read-write and `/tmp`, `/var/tmp`, `/dev/shm`, `/run/lock` and the workload home are writable by UID 1000. Path checks in file tools used `realpath`, which the kernel does not enforce.
* Review execution: Complete (post-merge acceptance critique)
* Assessed outcome: One critical refinement and one review finding, both implemented
* Parent decision: #44 reopened; fix delivered in a follow-up PR before acceptance is posted again.

<!-- rpi:refinement id=RF-001 -->
### RF-001 [Critical]: Enforce the `/workspace` boundary in the kernel for every handler

* Related scope: P01-T01, P01-T02, P02-T04; plan-critique PC-001 and PC-002.
* Resolution: New `images/confine-workspace` (Debian's essential `perl-base`, Landlock syscalls) runs after `drop-workload` for every handler argv. Writes are allowed only beneath `/workspace` (plus `/dev/null`). In `bash` mode the token-free image can be read and executed. In `files` mode only `/usr` and `/workspace` can be read. The wrapper fails closed (exit 91 with a fixed marker); `HostToolHandlers` rejects and records the call as `workspace confinement unavailable`. Evaluation and the mailbox relay are unchanged.
* Evidence: Live WSL test: an unconfined control write to `/tmp` and `/dev/shm` succeeds. Confined `bash` cannot write `/tmp`, `/var/tmp`, `/dev/shm`, `/home/workload` or `/run/lock`, or through a `/workspace` symlink to `/tmp`. `files` mode cannot read `/etc/hostname`. All earlier escape, oversize, timeout, identity and token checks still pass. 69 passed, 0 failed, 0 skipped.
* Residual: `bash` can still read the token-free image (Debian plus task packages, no secrets); no host data beyond `/workspace` is mounted.

<!-- rpi:refinement id=RF-002 -->
### RF-002 [Medium]: Remove UID 1000 ownership outside `/workspace`

* Source: independent code review of RF-001.
* Finding: Landlock does not mediate `chmod`, `utimensat` or `setxattr`. UID 1000 owned `/home/workload` and its dotfiles, so confined `bash` could still change metadata or store `user.*` xattrs outside `/workspace`.
* Resolution: `executor.Dockerfile` makes `/home/workload` root-owned (`0755`). The live test asserts that no inode outside `/workspace`, `/proc` and `/sys` is owned by UID or GID 1000, and that `chmod` and `touch -d` on the home directory fail. 69 passed, 0 failed, 0 skipped.