# maimai Timing Align 后端

后端包含两个同级项目：`src/MaimaiTimingAlign.Core/` 是独立的 .NET 9 媒体处理类库；`src/MaimaiTimingAlign.Api/` 是引用 Core 的 ASP.NET Core Web API，管理上传缓存、HTTP 契约和任务队列。后端目录独立维护 Git 历史。

## 环境要求

- .NET 9 SDK
- FFmpeg 与 ffprobe，且可从进程 PATH 中调用
- Windows 开发环境（当前启动配置）

## 启动

```powershell
dotnet run --project src/MaimaiTimingAlign.Api/backend.csproj
```

开发启动配置监听 `http://localhost:5236`，API 路由前缀为 `/api`。在 `backend/` 目录构建整个解决方案或单独发布 Web AOT：

```powershell
dotnet build ..\MaimaiTimingAlign.sln
dotnet publish src/MaimaiTimingAlign.Api/backend.csproj -c Release -r win-x64
```

## API 概览

| 方法 | 路径 | 用途 |
| --- | --- | --- |
| `POST` | `/api/media?name={filename}` | 上传 `application/octet-stream` 媒体文件 |
| `GET` | `/api/media/{id}` | 获取媒体信息 |
| `GET` | `/api/media/{id}/file` | 获取原始媒体文件，支持 Range |
| `POST` | `/api/analyses` | 提交对齐分析任务 |
| `GET` | `/api/jobs/{id}` | 查询分析或导出任务 |
| `DELETE` | `/api/jobs/{id}` | 请求取消任务 |
| `POST` | `/api/previews` | 生成 WAV 试听片段 |
| `POST` | `/api/exports` | 确认并提交 MP4 导出任务 |
| `GET` | `/api/exports/{id}/file` | 下载导出文件 |

完整数据结构、时间单位、状态和错误语义请参阅根目录 [BACKEND_API.md](../BACKEND_API.md)。可用 `backend.http` 作为 HTTP 请求示例。

## 配置与数据

- 默认上传大小上限为 16 GiB，可通过 `Media:MaxUploadBytes` 配置。
- Web 配置位于 API 项目下的 `appsettings*.json`；`Media:ffmpeg` 和 `Media:ffprobe` 可指定工具路径，默认从 PATH 查找。
- `Media:Directory` 默认仍为本机应用数据下的 `MaimaiTimingAlign/media`；既有 `.media` 和 `.json` 可直接按原 ID 读取。任务状态只保存在内存中。

## 直接调用 Core

桌面宿主引用 `src/MaimaiTimingAlign.Core/MaimaiTimingAlign.Core.csproj`（输出 `MaimaiTimingAlign.Core.dll`），使用命名空间 `MaimaiTimingAlign.Core`。无需启动 Web 服务；`OpenMediaAsync` 就地探测文件，不复制或接管原件。

```csharp
var processor = new MediaProcessor(ffmpegPath, ffprobePath);
var video = await processor.OpenMediaAsync(videoPath, token);
var source = await processor.OpenMediaAsync(sourcePath, token);
var settings = new AnalysisSettings(video, source, SourceRange: new Selection(1_000_000));
var result = await processor.AnalyzeAsync(settings, reportProgress, token);
```

`reportProgress` 是 `Action<int>`，可能在工作线程调用。所有时间均为整数微秒，选区左闭右开。`VideoStartUs` 是**音源选区起点**对应的录像时间。先由用户选择候选或调整落点，再构造 `MixSettings`；没有候选时可读取 `result.Diagnostic`。

```csharp
var mix = new MixSettings(video, source, confirmedStartUs, settings.SourceRange);
using (var preview = await processor.CreatePreviewAsync(mix, checkpoint: "late", token: token))
{
    // preview.Window 是原录像上的区间；等播放器关闭文件后再退出 using。
    await PlayUntilClosedAsync(preview.Path);
}
await processor.ExportAsync(mix, outputPath, reportProgress, overwrite: overwriteConfirmed, token: token);
```

试听文件由调用者释放。导出默认禁止覆盖；只有用户确认覆盖时才传 `overwrite: true`。Core 在目标目录渲染临时 MP4，成功后才移动到目标；提交前取消或失败会清理临时文件并保留已有成品。Web 下载路径仍由任务 ID 决定。
