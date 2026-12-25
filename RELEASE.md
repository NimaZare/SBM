# SBM v0.2.3

- Guided fresh installation for Ubuntu Server 22.04 and 24.04 x64, including dependency, DNS, port and release integrity checks.
- UFW setup with SSH port validation and timed recovery on first activation. Keep your current session open and confirm a second SSH login.
- New status dashboard, account colors and sbm about.
- Existing v0.2.2 hosts should use sbm upgrade with the Linux ZIP and its SHA-256 file. The fresh installer stops when it detects an existing installation.
- Public user-facing guides are separated from maintainer notes; the download-first installer command rejects unsuccessful, empty or checksum-mismatched downloads before execution.
