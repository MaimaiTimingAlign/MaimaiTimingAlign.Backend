# maimai Timing Align 后端

ASP.NET Core Web API，负责媒体上传和探测、音频匹配分析、后台任务、试听混音，以及确认后的 MP4 导出。后端目录独立维护 Git 历史。

## 环境要求

- .NET 9 SDK
- FFmpeg 与 ffprobe，且可从进程 PATH 中调用
- Windows 开发环境（当前启动配置）

## 启动

```powershell
dotnet restore
dotnet run
```

开发启动配置监听 `http://localhost:5236`，API 路由前缀为 `/api`。可在仓库根目录通过 solution 构建：

```powershell
dotnet build ..\MaimaiTimingAlign.sln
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
- 日志和允许主机配置位于 `appsettings.json`；开发环境使用 `appsettings.Development.json`。
- 媒体处理依赖外部 FFmpeg/ffprobe 可执行文件。
- 媒体与临时文件由 `MediaStore` 管理；当前任务状态保存在进程内存中，重启后不保证可继续查询。

## 主要模块

- `Program.cs`：HTTP 路由和异常响应。
- `Media/`：媒体存储、探测及混音/转码。
- `Alignment/`：音频特征提取、匹配及候选生成。
- `JobQueue.cs`：分析与导出任务生命周期。
- `Contracts.cs`：API 请求和响应模型。
