# PRFACTORY-116 - evidence

Base commit `39d4ebc4`, Windows 11, .NET 11.0.100, managed Debug build.

## Automated (T31)

- `WindowsRunJobsTests`, `WtTabProofTests`, `WindowsFollowUpTests`, `WindowsStopTests`: 34 passed, 0 skipped.
  No `ping` process was left.
- Red step: with `Start` calling `Process.Start` and `Check`/`End`/`Adopt` doing nothing, 32 of the 34 failed.
  The new tests were written after the code, so this was done against that stub.
- Also run: `ChatModelTests`, `WebConsoleServerTests`, `WtTabFallbackTests`, `JobTimeoutTests`,
  `WtInteractiveBackendTests`, `FollowUpJobTests`, `StopJobTests`, `StopAgentTests`, `FailedMemberTests`,
  `TabRestartOwnershipTests`: 254 passed, 1 skipped, 9 failed. The same 9 fail on `39d4ebc4`.

## Not done

- Publish: Native AOT fails on this computer (no Visual C++ build tools), so there is no published program.
- AC-9 (T28): a real agent on the published program. Open; needed before release.
- AC-17 with a real daemon stop (T29), and the console in a browser (T30).
- AC-7: Linux and macOS jobs run in CI.
