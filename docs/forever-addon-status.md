# Forever 插件适配现状（2026-11-05）

本机 `_forever_` 的 Wow.exe 是 1.60.1.70790，产品标识为 `wowf`。Interface 16001 的 API 与旧怀旧服不同；参考 [Forever UI 源码 API 文档](https://github.com/Gethe/wow-ui-source/tree/forever/Interface/AddOns/Blizzard_APIDocumentationGenerated) 和 [Forever API 迁移记录](https://github.com/Thunderz96/forever-addon-kit)。

本次补充 Classic TOC 的 16001，以及法术信息、法术消耗、物品信息和光环查询的现代 API 兼容入口；并未完成全量适配。`Versions.lua` 对秘密光环返回 nil，旧的光环缓存和像素协议会把不可读取视为没有光环：这不是可靠状态，不应据此运行自动战斗。其他被限制的值同样需要识别，不能通过显示接口或其他方式绕过限制。

后续工作：

1. 对照 Forever 客户端逐项检查插件加载、事件注册、技能书、动作条冷却、战斗日志、背包、任务与地图 API；缺失和受限制的能力要明确报告。
2. 修改像素协议和 C# 消费端，表达未知或受限状态，并在关键数据不可用时停止依赖这些数据的决策；不能沿用零值作为未知值。
3. 在客户端实际验证登录、目标切换、战斗前后、光环、技能书及背包更新，收集 Lua 错误并验证像素解码；同时回归旧客户端。
4. 数据和决策链验证完成之前，不应将当前插件视为可用的 Forever 机器人适配。

本次仅做 Lua 语法和模拟 API 冒烟检查，未安装到游戏目录，也没有实机加载或战斗验证。

## 实测（1.60.1.70790）

客户端实测 `UnitHealth("player")`、`UnitPower("player")`、`UnitHealth("target")` 和 `UnitHealthMax("target")` 为秘密值；对应最大玩家生命/资源及目标资源在该次测试不是秘密值。状态可能随场景变化。正常像素帧在更新报错时将不提交有效尾标记，避免读取不完整帧；这不会让受限制数据可用，也不替代游戏内的完整验证。
