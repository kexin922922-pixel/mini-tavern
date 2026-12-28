# 示例数据

本目录提供可直接导入 MiniTavern 的示例，用于快速体验角色卡与世界书功能。示例内容为虚构设定，可自由修改。

| 文件 | 说明 |
| --- | --- |
| `sample-character.json` | Character Card V2 格式示例角色卡「艾莉丝」 |
| `sample-world-info.json` | SillyTavern 风格世界书（World Info）示例 |

## 使用方法

1. 在 MiniTavern 中导入 `sample-character.json` 作为角色卡。
2. 导入 `sample-world-info.json` 作为世界书，并将其关联到该角色或对话。
3. 配置好模型后新建对话，在对话中提到「月光酒馆」「冒险者公会」等关键词即可触发对应世界书条目。

## 说明

- 角色卡中的 `{{char}}`、`{{user}}` 为宏，运行时会被替换为角色名与用户名。
- 世界书条目的 `key` 为触发词，`constant: true` 表示常驻生效。
