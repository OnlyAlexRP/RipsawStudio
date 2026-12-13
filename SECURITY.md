# Security policy

## Supported versions

Only the latest release gets fixes. Older versions are not patched; the upgrade is a download and an unzip.

| Version | Supported |
| ------- | --------- |
| Latest release | Yes |
| Anything older | No |

## Reporting a vulnerability

**Do not open a public issue for a security problem.**

Use GitHub's private reporting instead: go to the [Security tab](https://github.com/OnlyAlexRP/RipsawStudio/security) of this repository and click **Report a vulnerability**. It stays between you and the maintainer until a fix ships.

Useful in the report: what an attacker can do, how to reproduce it, the version you tested, and whether it needs a capture card plugged in.

Ripsaw Studio is maintained by one person. Expect an answer within a week, and a fix in the next release if the problem is real.

## What is in scope

The app, its update check, and the files it writes. Keep in mind what Ripsaw Studio actually does:

* It has no account, no server and no telemetry. The only request it makes is the version check against GitHub's public releases page.
* It writes settings, a crash log and diagnostics to `%APPDATA%\RipsawStudio`, replay buffers to `%TEMP%\RipsawStudio`, and captures to your Videos folder.
* It loads AMD and NVIDIA runtime libraries from its own `FrameGen` folder for frame generation.

Out of scope: vulnerabilities in the .NET runtime, in Windows, in capture card drivers, or in the AMD and NVIDIA components shipped with the app. Report those to their vendors. If the problem is that Ripsaw Studio uses one of them unsafely, that is in scope and worth reporting.
