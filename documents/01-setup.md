# 安装、引用与项目组织

[返回目录](README.md) | [下一章：核心模型](02-core-model.md)

## 前置条件

安装 .NET 8 SDK，并在仓库根目录验证：

```powershell
dotnet --version
dotnet restore TaskForkerLib.sln
dotnet build TaskForkerLib.sln --configuration Release --no-restore
```

## 推荐的解决方案结构

把跨进程契约放在独立项目中，让服务端和客户端引用同一份类型定义：

```text
MyProduct/
├─ MyProduct.Contracts/   # 接口、按值 DTO、共享 attribute
├─ MyProduct.Server/      # 服务实现与 ServerGuardian
├─ MyProduct.Client/      # ClientGuardian、UI 或任务逻辑
└─ MyProduct.sln
```

不要在服务端和客户端分别复制一份同名接口。远程方法选择依赖程序集限定类型名、参数类型和泛型参数；共享契约程序集可以避免签名漂移。

## 当前仓库结构

当前源码仓库按运行职责拆分，`documents/` 是规范使用指南的唯一维护入口：

```text
TaskForkerLib/
├─ src/
│  ├─ TaskForkerLib.Abstractions/    # 公共接口、句柄、消息和枚举
│  ├─ TaskForkerLib.Configuration/   # JSON、XML 和 .config 加载
│  ├─ TaskForkerLib.Protocol/        # 帧协议、类型分类和 MemoryPack
│  ├─ TaskForkerLib.Transport/       # Named Pipe、UDS、共享内存、UDP、TCP
│  ├─ TaskForkerLib.Remoting/        # RPC、代理、句柄、事件和远程反射
│  ├─ TaskForkerLib.Guardian/        # 握手、心跳、断线和重启
│  ├─ TaskForkerLib.Launcher/        # Wine、WSL、Box64、Box86 启动
│  └─ TaskForkerLib/                 # Facade 和 builder
├─ tests/TaskForkerLib.Tests/        # 集成和完成度场景
├─ samples/ExampleDemo/
│  ├─ ExampleDemo.Contracts/         # 控制台示例共享契约
│  ├─ ExampleDemo.Scenario1~9/       # 分主题示例
│  ├─ ExampleDemo.Unified/           # Scenario 1-8 统一进程入口
│  ├─ ExampleDemo.Launcher/          # 独立启动器示例
│  └─ ExampleDemo.Avalonia.*/        # GUI 契约、服务端和客户端
├─ documents/                        # 当前多文件使用指南
└─ TaskForkerLib.sln                 # 库、测试和示例解决方案
```

具体示例用途和运行命令见[示例场景与验收](20-example-scenarios.md)。

## 创建项目

```powershell
dotnet new sln -n MyProduct
dotnet new classlib -n MyProduct.Contracts -f net8.0
dotnet new console -n MyProduct.Server -f net8.0
dotnet new console -n MyProduct.Client -f net8.0

dotnet sln MyProduct.sln add MyProduct.Contracts/MyProduct.Contracts.csproj
dotnet sln MyProduct.sln add MyProduct.Server/MyProduct.Server.csproj
dotnet sln MyProduct.sln add MyProduct.Client/MyProduct.Client.csproj

dotnet add MyProduct.Server/MyProduct.Server.csproj reference MyProduct.Contracts/MyProduct.Contracts.csproj
dotnet add MyProduct.Client/MyProduct.Client.csproj reference MyProduct.Contracts/MyProduct.Contracts.csproj
```

## 引用当前源码库

当前仓库的标准入口项目是 `src/TaskForkerLib/TaskForkerLib.csproj`。根据你的目录关系添加项目引用：

```powershell
dotnet add MyProduct.Contracts/MyProduct.Contracts.csproj reference ..\TaskForkerLib\src\TaskForkerLib\TaskForkerLib.csproj
dotnet add MyProduct.Server/MyProduct.Server.csproj reference ..\TaskForkerLib\src\TaskForkerLib\TaskForkerLib.csproj
dotnet add MyProduct.Client/MyProduct.Client.csproj reference ..\TaskForkerLib\src\TaskForkerLib\TaskForkerLib.csproj
```

若契约项目使用 `[MemoryPackable]`，还需引用与库一致的 MemoryPack：

```powershell
dotnet add MyProduct.Contracts/MyProduct.Contracts.csproj package MemoryPack --version 1.21.1
```

契约项目也可以只引用 `TaskForkerLib.Abstractions`，但引用 facade 项目更简单，并能保证所有公共类型由同一源码基线解析。

## 建议的项目属性

```xml
<PropertyGroup>
  <TargetFramework>net8.0</TargetFramework>
  <ImplicitUsings>enable</ImplicitUsings>
  <Nullable>enable</Nullable>
</PropertyGroup>
```

## 常用命名空间

```csharp
using TaskForkerLib;
using TaskForkerLib.Abstractions;
using TaskForkerLib.Configuration;
using TaskForkerLib.Guardian;
using TaskForkerLib.Launcher;
using TaskForkerLib.Protocol;
using TaskForkerLib.Remoting;
using TaskForkerLib.Transport;
```

普通应用通常只需要前四个；远程反射再加入 `TaskForkerLib.Remoting`，虚拟化启动再加入 `TaskForkerLib.Launcher`。

## 发布两端

两端都以 `net8.0` 发布。框架依赖发布示例：

```powershell
dotnet publish MyProduct.Server/MyProduct.Server.csproj -c Release -o publish/server
dotnet publish MyProduct.Client/MyProduct.Client.csproj -c Release -o publish/client
```

按目标平台做 self-contained 发布时，由应用项目选择对应 RID，例如：

```powershell
dotnet publish MyProduct.Client/MyProduct.Client.csproj \
  -c Release -r win-x64 --self-contained true -o publish/client-win-x64
```

PowerShell 不使用反斜杠续行；实际执行时请写成一行，或使用 PowerShell 反引号。上面的换行仅用于展示参数。

使用 Wine、WSL、Box64 或 Box86 时，客户端发布目标必须与模拟环境和 CPU 架构相匹配。Launcher 只负责组合外部运行时，不会把一个错误 RID 的产物转换成正确产物。

## 建立基线检查

接入后至少保留以下自动化：

```powershell
dotnet restore MyProduct.sln
dotnet build MyProduct.sln -c Release --no-restore
dotnet run --project MyProduct.IntegrationTests/MyProduct.IntegrationTests.csproj -c Release
```

当前仓库自己的 `tests/TaskForkerLib.Tests` 是自执行控制台验收程序，不是 Test SDK 项目，因此仓库基线使用：

```powershell
dotnet run --project tests/TaskForkerLib.Tests/TaskForkerLib.Tests.csproj -c Release
```

它会逐项打印 `RUN`/`PASS`，任一断言失败则以非零退出码结束。应用项目也应增加一个真实双进程 smoke test，验证：服务查找、一次普通 RPC、一次服务端回调、一次远程对象释放，以及双方正常退出。仓库示例和验收命令见[示例场景与验收](20-example-scenarios.md)。
