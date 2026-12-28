# 常见问题

## 需要安装浏览器或 Node.js 吗？

不需要。MiniTavern 是原生 Windows 程序，单个 EXE 自包含运行。

## 免费吗？模型费用怎么算？

程序本身免费。免费自接模式下，你使用自己的 API Key，模型费用由你与所选服务商结算；也可以使用可选的 AI 辅助模式。

## 支持哪些角色卡和世界书格式？

支持 Character Card V2（JSON / PNG）角色卡，以及 SillyTavern 风格的世界书（World Info / Lorebook）导入导出。示例见 `../sample_data/`。

## 我的数据保存在哪里？安全吗？

角色、世界书、对话、设置与 API Key 保存在本机单个 JSON 文件中。请定期备份该文件，且不要把它提交到公开仓库或分享给他人。

## 模型没有回复或报错怎么办？

依次检查：API Key 是否有效、API 地址与模型名是否正确、网络是否可达、账户额度是否充足。错误码含义见 [模型配置](model-configuration.md)。

## 如何反馈问题？

请在本仓库提交 Issue，并附上 Windows 版本、所用模型服务商与报错信息（请勿附带 API Key）。
