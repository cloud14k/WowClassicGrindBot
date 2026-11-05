# Goal 系统停滞排查（2026-10-21）

## 修复结果

以下 9 项已完成代码修复，下面的排查正文保留修复前的证据与行号。

| 清单项 | 修复后的行为 |
| --- | --- |
| 1. 恢复/巡路冲突 | 移除禁用恢复 120 秒的逻辑，保留战斗恢复搜索，按 Tab 冷却进行搜索和定向转身；保留巡路的伤害/尸体保护条件。 |
| 2. 无限等待 | 等待使用剩余截止时间、进程/会话/控制取消；缺帧超过 1 秒时释放输入并暂停会话；Pause/Stop 在取得执行锁前中断等待。未完成的 OnEnter 恢复后重新完成初始化。 |
| 3. 战斗超时锁存 | 按目标 GUID、血量进展重置无进展计时；暂停时间不计入；清目标按秒重试，连续 3 次失败后明确停止。 |
| 4. 接近探测开战 | 玩家或宠物进入战斗时取消探测并继续接近；战斗中同样执行 15 秒追赶期限，清目标有重试上限。 |
| 5. 坏路点挂起 | 巡路订阅失败事件并跳点，连续 3 个失败后停止并记录原因；无恢复处理的 blocked 导航直接报告失败。 |
| 6. 目标移交后不恢复 | 拒绝不允许处理的友方目标；GOAP 继续选择巡路且目标移交超过 750ms 时，清理目标并重启导航所用的取消源。 |
| 7. 接近恢复无上限 | 增加独立 10 秒恢复期限，按键一直被软目标拒绝也会清目标；清目标失败有限重试，不再永久排除同一 GUID 后空转。 |
| 8. 软目标角度错误 | 累加相邻帧的环绕角度，转满一圈或 2.5 秒后侧移；死亡/离战退出，异常/取消时 finally 释放转向键。 |
| 9. 受控施法无限等待 | debuff 数量未变时最多等待一个 400ms 窗口后重新决策，传递施法取消并检查死亡。 |

同时处理排查附记中的空生成路线访问 path[0]、跨线程 Queue、寻路线程异常未反馈、寻路请求无截止时间问题：使用 ConcurrentQueue，异常传回 Goal，30 秒仍未完成的请求明确报错。后端不支持取消的同步寻路计算不能被强制中止，但不会继续把角色挂在一个无反馈的寻路 Goal 上。

新增回归套件：`CoreTests/Test_GoalLiveness.cs`，不连接真实游戏，使用现有 FakeInput。覆盖缺帧与取消、真实 Pause 的执行锁、换怪/进展/暂停后的战斗计时、失败清目标重试上限、探测开战、目标移交、真实 Navigation 跳点与空路径、软目标转圈/异常释放、固定 debuff 数量。

验证命令：

```powershell
dotnet run --project CoreTests/CoreTests.csproj -c Release --no-restore -- goal-liveness
dotnet run --project CoreTests/CoreTests.csproj -c Release --no-build -- combat-recovery
dotnet build BaoServer/BlazorServer.csproj -c Release --no-restore -o D:/work/business/wowespidf/local/goal-audit-20261021/server -p:UseAppHost=false -v quiet
```

以上套件与服务端独立构建已通过。普通服务端输出目录被正在运行的 espidf 进程锁定，因此使用独立目录验证，未停止当前服务。当前进程仍需重启加载新代码；未进行游戏内实测。旧的 local/goal-audit-20261021/Program.cs 是修复前的临时复现程序，修复后应运行上述正式回归套件。

## 补充修复：其他玩家击杀目标后仍显示 Combat

补充场景：目标血量归零，旧插件的 UNIT_HEALTH 回调可能先于 UnitIsDead 状态变化执行；事件缓存继续显示存活，而没有本人的击杀归属消息。此时不能依靠击杀队列退出战斗，也不能把别人的尸体直接算作自己的拾取目标。

- BitCache 每帧刷新当前目标的存在/死亡状态及宠物目标死亡状态，避免依赖事件刷新死亡位。
- AddonBits 对存在且有 GUID、已知最大生命值大于零、当前生命值为零的目标设置死亡状态，兼容尚未更新的旧插件。最大生命值未知的零值和剩余一滴血都不会触发该兜底。
- CombatLog 将“观察到死亡”的战斗记录清理与“获得击杀归属”的事件分开：删除该 GUID 的伤害、威胁和 ToPull 记录，保留其他攻击者。只有原有归属队列消息才触发 KillCredit、击杀统计和尸体处理。
- CombatGoal 在允许执行和执行首帧检查目标存活；死亡/丢失时先停止攻击并清目标，仍有其他攻击者就重新搜索。脱战后保留宠物仍选中的死亡 GUID，避免再次 assist 回尸体。

新增了 14 条相关断言，先验证旧代码在“已知血量归零但死亡位仍为存活”场景失败，再修复为通过。当前 goal-liveness 共 52 条断言通过；combat-recovery 通过；服务端独立输出构建 0 错误。覆盖无归属死亡、真实 GOAP 世界状态切换、仍有攻击者、宠物单独战斗结束、死亡位明确但健康值未知、正常归属击杀仍只计一次。

生效需要重启后端，并将修改后的 DataToColor 插件部署到游戏目录后执行 `/reload`。未进行真实游戏内回放；旧插件也可由后端的血量兜底识别这类死亡，但建议同时更新插件。

## 修复前排查记录

基线：`d2bd3c84`，开始检查时工作区干净。本次为缺陷排查，未修改生产代码。

检查范围：GOAP 规划与执行、GoalFactory 注册、巡路和异步寻路、接近/拉怪/战斗、威胁恢复、施法错误处理、等待与暂停/停止、输入发送。审阅了 10 月 19—21 日日志；20、21 日所检索日志未提供相应停滞事件，19 日有明确证据。

结论：不能把这些现象归结为一个原因。确认了以下 9 处停滞缺陷，其中 6 组以实际生产类的隔离调用复现，1 组以角度计算验证，另外 2 组由控制流确认。没有进行真实游戏回放，不能断言每一处都触发了用户这一次观察到的停滞。

## 1. [P1] 战斗恢复让位给无法执行的巡路，产生无计划窗口

- `Core/GoalsComponent/ThreatFinder.cs:139`：两次搜索失败后设置 120 秒的 `RouteFallbackActive`。
- `Core/Goals/FindThreatGoal.cs:62`：fallback 生效后停止执行威胁恢复。
- `Core/Goals/FollowRouteGoal.cs:154`：普通巡路仍要求没有造成/受到伤害，也不能有待处理尸体。
- 因此，有伤害记录且没目标时，恢复被禁用，巡路又被前置条件排除；其他目标也不满足时得到 NO PLAN。没有巡路模块的独立战斗测试同样会被禁用恢复。
- 隔离测试：真实 FindThreatGoal、FollowRouteGoal 的前置条件和 GoapPlanner，在有伤害记录的状态下返回空计划。
- 日志证据：`BaoServer/out20261019.log:22486`，10:46:05.029 宣布让位；下一条 10:46:05.060 即 NO PLAN。报告列出 4 个伤害来源、Find Threat `run=False`、Follow `unmet: !Damage Taken, !Killing blow`。10:46:05.942 外部目标状态变化后重新进入 Approach，因此**这次日志中的空计划不到一秒，并不能说它实际持续了 120 秒**。
- 修复方向：只有确认存在可运行的恢复移动目标时才让位；仍有威胁时保留有间隔的搜索/转向。不能只去掉巡路的战斗保护条件。

## 2. [P1] 等待画面没有截止时间，外层超时和停止都可能失效

- `Core/GoalsComponent/Wait.cs:21`：无参数 Update 调用无限 `globalTime.Wait()`，忽略构造时保存的取消 token。
- `Wait.cs:71` 等 Until/Till/AfterEquals 内部仍调用无限 Update；外层检查时间并不能中断内层等待。带 token 的 Until 也在两次无限等待之间才检查 token。
- `Core/GOAP/GoapAgent.cs:389`：执行 Goal.Update 时持有 `controlSync`，Pause、Active=false 同样需要此锁。卡在等待里的 tick 会让暂停/停止拿不到锁；Dispose 取消 session token 也不能唤醒无参数 Update。
- `Core/Addon/AddonReader.cs:184`：插件重初始化未完成时故意不发布 DataReady，说明等待新帧中断是实际存在的状态，而不只是测试构造。
- 隔离测试：Until(40ms) 在 250ms 后仍未返回；构造 token 已取消时 Update 仍不退出；测试最后人工发布帧收尾。
- 修复方向：有期限的等待必须把剩余时间传到最内层；取消必须传递到阻塞处。丢失画面时应释放输入并暂停执行，不能把“超时”当成拿到新帧继续使用旧状态。

## 3. [P1] CombatGoal 超时后永久返回，不验证清目标是否成功

- `Core/Goals/CombatGoal.cs:213`：180 秒后先将 `timeoutHandled=true`，只清目标一次；此后 HandleCombatTimeout 永远 true，Update 在执行战斗动作之前返回。
- 若清目标没有生效，或下个规划 tick 前又获得活目标，GOAP 可能仍选择同一个 CombatGoal，不会再次调用 OnEnter，锁存不会重置。
- 隔离测试：超时触发后保留活目标，再换另一个 GUID；第二次处理仍直接返回，未发送任何恢复输入。
- 同一个 goal 内换怪也不重置 `combatStartedAt`；暂停时间也计入 180 秒，因为 CombatGoal 不实现 IGoapEventListener。长战斗/暂停可以提前触发这一分支。
- 修复方向：按目标 GUID 和实际进展维护超时；将恢复写成可确认、有上限的状态转换，失败重试或明确暂停，不能在运行中的 Goal 留下永久空返回。

## 4. [P1] 接近目标的异步探测遇到开战，状态机不再推进

- `Core/Goals/ApproachTargetGoal.cs:192`：ProbeInFlight 时禁止接近按键。
- 紧接着 `:195`：只有非战斗状态才调用 NonCombatApproach，而处理 Settling/SwappingBack 的代码只在这个函数内执行。
- 在 300ms 探测窗口内进入战斗，目标仍在接近范围外、且 target combat/ToPull 检查通过时，ApproachGoal 可以一直被选中，但探测不会完成，接近也不会发送。非战斗函数内的卡住和 15 秒追赶超时同时失效。
- 隔离测试：构造已过截止时间的 Settling 状态，进入战斗且明确处于战斗距离外；多次 Update 后 probe 不变、没有输入。
- 修复方向：战斗开始时明确终止/结算探测；战斗中的接近也必须有进展检测和总时限。

## 5. [P1] 寻路失败会永久挂起，FollowRouteGoal 没有处理失败事件

- `Core/GoalsComponent/Navigation.cs:759`：LocalPathingApi 的平滑路径、目标 Z=0、连续三次非平凡空路径，设置 `routeBlocked=true`，停止移动并发 OnNoPathFound。
- `Navigation.cs:208`：此后 Update 直接返回，绕过重新寻路、卡住恢复和终点事件。
- `Core/Goals/FollowRouteGoal.cs:143` 附近只订阅路径完成、终点、路点事件，没有订阅 OnNoPathFound。Wander/Mail/AdhocNPC 有订阅，巡路没有。
- routeBlocked 仅在 SetWayPoints/SkipCurrentWaypoint 清除，Stop/Resume 不清除；保留路点时重新进入 FollowRoute 通常只 Resume，因此普通退出再进入也不能保证恢复。
- 证据等级：控制流确认；未在此次日志中找到触发 `Unreachable waypoint` 的记录。
- 修复方向：将“阻塞”显式传给 goal，提供有限重试、跳点或明确失败/暂停策略，并让 UI 显示失败原因。避免每帧无限重试。

## 6. [P2] 巡路因发现目标取消后，只要目标还在就不恢复导航

- `FollowRouteGoal.cs:358` 的目标有效检查只是 Target_NotDead；通过黑名单检查后 `:371` 取消导航 token。
- `:337` 只有 `!bits.Target()` 才重建线程。若仍有活目标，但 Pull/Approach/Combat 的前置条件不成立，规划仍选中 Follow，Follow 本身不再调用 navigation.Update。
- 例：NoBlacklist 模式下保留友方活目标；具体 profile 的目标筛选会影响能否触发，不能认定所有 Grind 配置都必现。
- 隔离测试：注入“目标线程已取消”的状态，保留友方活目标；多次真实 FollowRoute.Update 后仍可运行、token 仍取消、没有输入。
- 修复方向：依据目标是否能交给后续 goal 判断移交成功；移交超时或目标不可处理时恢复导航/清理目标，而非仅判断存在目标。

## 7. [P2] ApproachRecovery 的重试上限对被拒绝的按键无效

- `Core/Goals/ApproachRecoveryGoal.cs:145`：只有 TryPress 成功才增加 retries；失败直接返回，没有独立总截止时间。
- `Core/GoalsComponent/ApproachExecutor.cs:18`：死软目标、被标记软目标、非 Creature 软目标会持续拒绝输入。
- 在 CombatRange=true、PullRange=false 的恢复区间，可一直显示 Approach Recovery，retries 永远为 0，永远达不到“3 次后清目标”。
- 隔离测试：Rogue 处于近战范围、技能范围位为空、非战斗，死软目标阻止输入；模拟已停滞 60 秒后，5 次 Update 的 retries 仍为 0，Goal 仍可运行。
- 修复方向：区分冷却暂缓与目标阻塞；对阻塞状态设置独立总时限和明确恢复动作。

## 8. [P1] 死软目标的整圈退出条件在数学上永远不成立

- `Core/GoalsComponent/ThreatFinder.cs:193`：循环等待死软目标消失，无 deadline，也没有死亡/战斗结束的退出条件。
- `:199` 将相对初始朝向的角度折叠到 [0, π]；`:204` 使用赋值而非累计；`:207` 却要求达到 `2π - 0.2`。
- 计算验证：最大值 3.142，阈值 6.083，整圈后侧移分支不可达。死软目标持续存在时，主线程会一直停在这里转向，不能回到 Combat.Update，也无法运行它的 180 秒超时。
- 19 日日志出现过这条恢复入口，但这只能证明该分支实际使用过，不能证明那些入口均发生无限循环。
- 修复方向：累计相邻帧的带环绕角度增量，并增加墙钟时限、取消/死亡退出与 finally 释放转向键。

## 9. [P2] 受控施法错误等待的是 debuff 数量变化，且没有超时

- `Core/GoalsComponent/ReactCastError.cs:90`：眩晕/平静错误后，直接 `wait.While(() => debuffCount == currentCount)`。
- 数量不等于控制状态：读到控制结束后的剩余 debuff，或控制结束同时另一个 debuff 补位时，数量可以不变。玩家已能行动，执行线程却继续等待。
- 没有总时限、目标死亡、角色死亡或施法 watchdog token 检查，即使帧持续到达也不能回到 GOAP 重新决策。
- 证据等级：控制流确认，未复现真实客户端 debuff 更新时序。
- 修复方向：每 tick 有限返回并重试，或等待明确控制状态；至少加入取消、死亡和截止时间。

## 验证与附加风险

- `dotnet build Core/Core.csproj -c Release --no-restore -v quiet`：通过，0 错误，52 个已有警告。
- `dotnet run --project CoreTests/CoreTests.csproj -c Release --no-restore -- combat-recovery`：失败于 `Test_CombatRecovery.cs:90`。测试要求 Tab 无目标后转向，实际 ThreatFinder 已改为仅 Tab/让位；这是现有测试与实现不一致，不是本次修改造成。不要简单改成“当前行为即正确”，应先确定恢复策略。
- 隔离复现：`dotnet run --project local/goal-audit-20261021/GoalAudit.csproj -c Release --no-restore`。测试引用实际 Core 项目，并复用现有 FakeInput；无 Windows/游戏输入。私有状态通过反射注入以模拟超时/竞态窗口；不是端到端重现。路径测试仅构建真实 FollowRoute 的条件/控制分支，不运行寻路占位对象。
- 复现源代码：`local/goal-audit-20261021/Program.cs`；输出：同目录 `results.txt`。这些“REPRODUCED”表示确认旧缺陷存在，不能当作修复后的回归通过。
- 异步寻路额外风险：`Navigation.cs:96` 的两个 Queue 跨线程读写没有同步；线程仅捕获特定原生库加载异常；FindWorldRoute 没有请求截止时间。这些需要单独的并发/异常注入测试，本次未把它们计为已复现卡死根因。
- ESP32 HID 在窗口失焦时会主动暂停输出，并在 WaitForForeground 等待。这是现有设计；排障时应与“游戏在前台仍不动”区别。因其等待位于持有 controlSync 的执行链上，停止响应仍受第 2 项同类结构限制。
- 生成路径失败也有边界问题：EnsureGenerated 将路径置空后，Resume 仍继续 RefillWaypoints，随后访问 path[0]。这会停止会话并记录 worker 异常，属于明确报错型退出，与本报告重点的静默停滞不同。

建议修复顺序：先处理有日志支持的恢复/巡路冲突，以及 Wait 的可取消、有界等待；再处理 Combat 超时锁存和 Approach 状态机；最后统一导航失败与软目标/施法错误的恢复策略。新增回归测试应断言“能够再次行动或明确停止”，不能只断言 Goal 名称发生变化。
