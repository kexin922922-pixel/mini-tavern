# 快速开始

MiniTavern 是轻量、原生 Windows AI 角色扮演前端：无需浏览器、无需安装 Node.js，下载单个 EXE 即可运行。

## 系统要求

- Windows 10/11（x64）
- 自备的 AI 模型 API（OpenAI 兼容格式），或可选的 AI 辅助模式

## 第一次运行

1. 从 GitHub Release 下载 `MiniTavern.exe`，双击运行。
2. 在模型配置中选择服务商，填入 API 地址、API Key 并拉取模型列表，选择要使用的模型。
3. 导入或新建一张角色卡（支持 Character Card V2 JSON / PNG），也可以先使用 `sample_data/` 中的示例。
4. （可选）导入或编辑世界书（World Info / Lorebook），为对话添加设定条目。
5. 新建对话开始聊天。流式输出、重新生成、编辑、删除与继续生成均在对话界面内完成。

## 数据保存

- 角色、世界书、对话、设置与密钥保存在本地单个 JSON 文件中，请自行备份该文件。
- API Key 只保存在本机，不会上传到本仓库。切勿把本地数据文件提交到 Git。

## 从源码构建

需要 .NET 8 SDK：

```powershell
dotnet publish desktop/MiniTavern.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

产物为单个自包含的 `MiniTavern.exe`。

## 进一步阅读

- [模型配置](model-configuration.md)
- [常见问题](faq.md)
- [示例数据](../sample_data/README.md)
