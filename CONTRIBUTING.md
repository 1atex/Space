# Contributing to Space

Start with a small change and a test that reproduces the problem. Include the affected client and server versions, the expected result and the checks you ran. Keep the [English](README.md) and [Russian](README.ru.md) guides in sync when behavior changes.

## Linux

Use the Go version in [portal/go.mod](portal/go.mod), Python 3.12+, Node.js and Docker Compose v2. Run from the repository root. The Go modules share a local dependency, so keep `portal/` and `transfer/` next to each other.

```sh
go -C portal test -mod=readonly -count=1 ./...
go -C transfer test -mod=readonly -count=1 ./...
python3 -m unittest discover -s selfhost
python3 -m unittest discover -s tools
for script in portal/static/*.js; do node --check "$script" || exit 1; done
SPACE_DOMAIN=drive.example.org docker compose -f selfhost/compose.yaml build portal
```

The image build needs the repository root, including `LICENSE`. It does not start any services. Run deployment and restore experiments on a disposable Docker host.

## Windows

Use Windows x64, .NET Framework 4.8, WinFsp 2.2, MSVC x64 and the Windows SDK. These commands compile a development build and run the test suites without mounting a drive.

```powershell
.\client\build.ps1
.\client\tests\run.ps1
Get-ChildItem .\client\tests\*Tests.ps1 | ForEach-Object { & $_.FullName }
.\tests\UpdateTests.ps1
```

For file system changes, also run `.\client\tests\OfflineTests.ps1 -MountDrive` with a free drive letter. For memory changes, report total working set, private working set and private bytes separately. Include the idle interval and repeat the measurement after a transfer.

## Before opening a pull request

Review the staged diff for deployment data, personal paths, access links, backup archives and signing material. Use synthetic data for screenshots and fixtures. Keep release builds outside the source tree. The portal image includes dependency notices under `/licenses`. The bundled [WinFsp installer](https://github.com/winfsp/winfsp/releases/tag/v2.2) carries its own license.
