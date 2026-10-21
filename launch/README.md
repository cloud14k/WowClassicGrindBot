# Twinkle14k launcher and updater

`Launch.exe` uses WinSCP to synchronize the program directory from one fixed FTP directory. There are no version folders, `latest.json`, or manifest files. WinSCP downloads files it considers changed; the launcher stages the result, applies file changes with rollback support, then starts `espidf.exe`. If synchronization fails, the launcher displays the error and exits without starting the installed program. WinSCP logs are kept in `<install root>/logs/launcher/` with a timestamp, and the error message includes the end of the log.

## FTP directory

Publish the complete contents of `BaoServer`'s `dotnet publish` output directly to one remote directory:

```text
FTP root/
  Twinkle14k/
    app/
      espidf.exe
      *.dll
      ...
```

Set `RemoteApplicationDirectory` in `updater.json` to the FTP path for that `app` directory, currently `/FTP/DATAS/share/Twinkle14k/app`. On each release, upload the new publish output into the same directory, allowing files to be replaced. Remove obsolete program files from the FTP directory so the next synchronization removes them from the local program folder too.

## Client installation

The client installation layout is:

```text
Twinkle14k/
  launch/
    Upload-App.bat    double-click: compare local app -> FTP, then confirm
    Download-App.bat  double-click: compare FTP -> local app, then confirm
    Sync-App.ps1      shared comparison and confirmation helper
    Launch.exe, updater.json, updater.example.json, WinSCP.exe, WinSCP.ini
  app/        installed program files
  json/       user/runtime data, kept outside program updates
```

Install WinSCP on each client computer and save a site named `Twinkle14kUpdates`. Use a secure protocol supported by the server, preferably SFTP or FTPS. Then copy the complete installation folder and configure `launch/updater.json`:

```json
{
  "InstallRoot": "",
  "WinScpPath": "",
  "WinScpSession": "Twinkle14kUpdates",
  "RemoteApplicationDirectory": "/FTP/DATAS/share/Twinkle14k/app",
  "ApplicationRelativePath": "app/espidf.exe",
  "ApplicationArguments": [],
  "BrowserUrl": "http://localhost:5000",
  "PreservedPaths": [
    "appsettings.json",
    "addon_config.json",
    "frame_config.json",
    "data_config.json",
    "decision-settings.json",
    "input-backend.json",
    "training-data/",
    "logs/"
  ]
}
```

`WinScpPath` can stay empty when WinSCP is installed in its standard location. For a portable copy, put `WinSCP.exe` and `WinSCP.ini` together, then set the full path of `WinSCP.exe` in this field. A relative path such as `WinSCP.exe` is resolved from the `launch` directory. The launcher starts WinSCP from that directory so it loads the saved site from the neighboring INI file. The saved site credentials are in that INI file. Do not use plain FTP over an untrusted network.

## Build and publish

From the repository root, publish the program and launcher:

```powershell
dotnet publish .\BaoServer\BlazorServer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o .\artifacts\Twinkle14k\app
dotnet publish .\launch\Launch.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o .\artifacts\Twinkle14k\launch
```

`Launch.csproj` publishes both BAT entry points, `Sync-App.ps1`, the config example, and this README automatically. There is no separate installation script. Put a portable `WinSCP.exe` (and optional `WinSCP.com`) in the source `launch/` directory to include it in every publish. Put the saved FTP sites in `launch/WinSCP.ini` and optional private settings in `launch/updater.json`; these local files are ignored by Git. On the first publish, the project creates `updater.json` from the private settings or the example and copies the INI if available. Later publishes preserve the output directory's existing `updater.json` and `WinSCP.ini`. Old generated `Upload-App.ps1`, `Download-App.ps1`, and `Install-TransferTools.ps1` wrappers are removed from the publish directory.

Upload the contents of `artifacts\Twinkle14k\app` into the FTP `Twinkle14k/app` directory. Keep `json/` separate from this directory. Run `launch/Launch.exe` on the client to synchronize and start the program. Pass `--no-start` to synchronize without starting it, or `--install-root <path>` if the installation root is not the parent of `launch/`.

## 双击比较、上传或下载

执行上面的 `launch` 发布命令后，在 `artifacts\Twinkle14k\launch` 内直接双击两个批处理，
它们与 `Sync-App.ps1`、WinSCP 和配置文件放在一起，操作上一级的 `app`。
整套 `Twinkle14k` 文件夹可以复制到其他位置，脚本始终按自身位置找到旁边的 `app`，
不依赖仓库路径、当前工作目录或 `release` 目录。

1. 双击 **Upload-App.bat**：比较本地 `app` 与 FTP，预选本地 → FTP 的新增和覆盖操作。
2. 双击 **Download-App.bat**：比较 FTP 与本地 `app`，预选 FTP → 本地的新增和覆盖操作。
3. WinSCP 自动连接并比较，然后弹出差异清单，显示文件路径、两侧大小、修改时间和操作方向。
   可以取消勾选不想传输的项目；检查后点击 **确定 / OK** 才传输，**取消 / Cancel** 则退出。

使用 WinSCP 原生清单直接执行所选操作，不再解析英文日志，也不会在确认后重新比较并追加文件。
传输进度与错误在 WinSCP 窗口中显示。默认不勾选删除操作；仅在目标一侧存在的文件也会显示，
保持未选中即可保留它们。日志保存在 `logs\transfer`。下载前请退出该目录中的 `espidf.exe`。

两个入口都读取所在目录的 `updater.json`，只同步上一级的 `app`，不会触及与 `app` 并列的 `Json`。
支持 `WinScpPath`（相对于配置目录）、`WinScpSession`、`RemoteApplicationDirectory`，
可选 `WinScpIniPath` 指定 INI。默认读取配置目录或 WinSCP.exe 旁的 INI；运行时使用临时副本，
窗口关闭后清理。没有 INI 时使用当前 Windows 用户在 WinSCP 中保存的站点。
连接站点之前会强制把本地初始目录设为当前安装位置的 `app`，远程初始目录设为
`RemoteApplicationDirectory`，所以复制到其他用户名或其他盘符后，不会尝试打开旧电脑的桌面目录。
请保留站点 INI，不要把含有登录信息的文件提交到 Git。

配置、`input-backend.json`、`training-data/`、`logs/`、日志和 PDB 默认排除，
并合并配置中的 `PreservedPaths`。比较修改时间和文件大小，来源较旧的不同文件也会列入清单，
因此检查方向和清单后再确认。时间与大小均相同的文件不会进行内容校验。

需要从命令行指定另一个安装目录时，可以使用：

```powershell
.\artifacts\Twinkle14k\launch\Upload-App.bat -InstallRoot D:\another\Twinkle14k
.\artifacts\Twinkle14k\launch\Download-App.bat -InstallRoot D:\another\Twinkle14k
```

每次仍然显示确认清单；旧的 `-Apply` 直接上传参数已移除。
`Launch.exe` 保留原有自动更新并启动程序的用途，手动比较与确认请使用以上两个批处理。
实现使用 [WinSCP 命令行同步](https://winscp.net/eng/docs/commandline#operations)、
[预览设置](https://winscp.net/eng/docs/rawconfig) 和
[原生差异清单](https://winscp.net/eng/docs/ui_synchronize_checklist)。

The updater preserves existing app configuration files, `input-backend.json`, `training-data/`, `logs/`, and `.log` files. `input-backend.json` is always preserved, including for clients whose older `updater.json` does not list it. The sibling `json/` directory is outside the update scope. FTP synchronization compares file timestamps and sizes; keep upload timestamps accurate so same-size changes are detected reliably.
