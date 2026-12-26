# CampusRelay Client 测试与 CI

`CampusRelayClient.Smoke` 是一个控制台冒烟测试程序，用于验证客户端关键逻辑与窗口可创建性。

## 本地命令

```powershell
dotnet build tests\CampusRelayClient.Smoke\CampusRelayClient.Smoke.csproj -c Release
dotnet run --project tests\CampusRelayClient.Smoke\CampusRelayClient.Smoke.csproj -c Release --no-build -- --version-check
dotnet run --project tests\CampusRelayClient.Smoke\CampusRelayClient.Smoke.csproj -c Release --no-build -- --title-check
```

## GitHub Actions

- `.github/workflows/client-ci.yml`：相关路径的 push / Pull Request 自动编译客户端和 Smoke 项目，运行 `--version-check` 与 `--title-check`，publish win-x64 自包含版本，并将平铺 ZIP（根目录直接包含 `CampusRelayClient.App.exe`）及 SHA-256 上传为 Actions artifact（保留 14 天）。普通提交不会创建 Release。
- `.github/workflows/client-release.yml`：推送 `v*` tag 或手动指定已有 tag 时运行，校验 tag 与 csproj Version 一致，构建并创建或更新对应的 GitHub Release 资产。
