# 通知业务响应契约核验（2026-11-29）

本次以官方文档的返回参数和示例核对实现，使用伪造地址及脱敏 HTTP 替身验证，未发送真实机器人消息。网页为参考资料，没有执行网页中的示例调用。

| 渠道 | 官方资料 | 核验结果与采用策略 |
| --- | --- | --- |
| 飞书 | [自定义机器人使用指南](https://open.feishu.cn/document/client-docs/bot-v3/add-custom-bot)，页面显示更新于 2025-03-27 | 成功示例同时包含数字 `code: 0` 和 `StatusCode: 0`。正文说明后者为历史兼容字段，不建议使用。实现接受 `code` 或历史 `StatusCode`，出现多个业务码时必须全部为零，冲突即保留待发队列。 |
| 钉钉 | [自定义机器人发送消息 OpenAPI](https://open.dingtalk.com/document/orgapp/custom-robots-send-group-messages) | 返回参数明确将 `errcode` 定义为 Number，零为成功；网页响应示例却把零写为字符串。当前严格按返回参数类型接受数字零，字符串码按格式无效处理并保留队列。该文档内部差异不能证明真实服务会返回字符串，未用真实机器人验证这点。 |
| 企业微信 | [消息推送配置说明](https://developer.work.weixin.qq.com/document/path/91770)，页面显示更新于 2025-08-07 | 本页已核对消息发送接口及安全说明；可见的 `errcode: 0` / `errmsg: ok` 返回示例位于文件上传接口，不能把它当成发送接口的真实成功样本。发送确认采用现有 `errcode` 数字零约定并以替身验证；无真实发送回包。 |

脱敏测试样例固定在 `tests/NetGuardian.Tests/NotificationResponseTests.cs`：企业微信和钉钉的 `{"errcode":0}`、非零错误码，飞书的 `{"code":0}`、历史 `{"StatusCode":0}` 及两字段冲突。还覆盖缺失字段、空正文、无效 JSON、HTTP 错误、响应超过 64 KiB、取消与并发补发；通用 Webhook 保持 HTTP 2xx 即确认。

以上是文档和替身验证的覆盖范围。钉钉字符串业务码兼容及三个真实渠道的端到端送达可作为后续验证项，需以真实响应为依据，不因文档壳页面或单个示例就推断现场已经通过。