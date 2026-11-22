# 地图、导航与拾取修复（2026-11-16）

对应本次审查第 1、2、3、5、6、7、8 点。第 4 点经用户确认是预期设计：继续手动释放和取回尸体，不改自动复活设置。

## 行为变化

- 撤销 464 个路线文件中的批量生成高度，保留原有手工高度和 34 个文件内既有的坐标调整。430 个文件因此恢复为 HEAD 内容。不能把“离世界高度零最近的多边形”当作路线作者指定的楼层。
- LocalPathingApi 和 WorldRoute2 保留请求中的未知高度及室内提示；磁盘缓存寻路把未知目标交给端点解析器，根据起点楼层解析，避免重新推断出地下层。显式指定的高度仍保持严格校验。
- 拾取接近阶段最多 20 秒，其中移动等待最多 10 秒；发现交易后刷新独立的逐物品完成预算。失败保留尸体并在同一 Goal 中重试，最多 3 次后明确记录放弃，避免一次超时就丢记录或永远占用 Goal。
- 键盘、软交互和鼠标拾取统一绑定实际尸体 GUID。开始交互后，回退流程不能换到另一具尸体；完成标记、地图清理和剥皮位置都使用绑定的尸体。鼠标扫描在点击前读取并校验鼠标下的尸体身份。
- 仅插件的击杀归属队列能产生待拾取尸体。“观察到死亡”继续清理威胁，但不生成击杀统计。插件线程只投递不可变事件，GOAP 线程统一去重、更新计数和分发尸体事件；停止前排队的事件不能进入下一次激活。
- 地图恢复显示待拾取、待剥皮 POI、名称及估计范围。POI 读取使用加锁快照，拾取完成按对应位置删除，避免并发枚举异常和误删最近的另一具尸体。
- Navmesh 的短距离路点也经过寻路。空路径保留失败含义，连续失败后交给 Goal 恢复，不再把 10 码内的不可达查询改成直走；传统 SpotAStar 的既有快捷行为保留。

## 验证

```powershell
dotnet run --project CoreTests/CoreTests.csproj -c Release -- corpse-navigation
dotnet run --project CoreTests/CoreTests.csproj -c Release -- goal-liveness
dotnet run --project CoreTests/CoreTests.csproj -c Release -- p45
dotnet run --project CoreTests/CoreTests.csproj -c Release -- combat-recovery
dotnet run --project CoreTests/CoreTests.csproj -c Release -- navmesh
```

新增 corpse-navigation 离线回归使用现有 FakeInput，不发送游戏输入，覆盖多尸体清理、剥皮位置、交互后禁止换尸体、失败重试、接近与多物品交易分别超过 3 秒、无归属死亡、并发重复击杀通知、停止后事件隔离，以及短距离空路径处理。P4.5 增加了偏差超过 50 码的推断高度回归，仍拒绝错误的显式目标高度。

修正了原 goal-liveness 测试夹具中缺失的 PlayerReader/安全元数据 Reader，并同步“战斗结束保留死亡目标供拾取”的既有行为断言。

本机真实缓存检查使用 `Json/PathInfo/navmesh/forever/Kalimdor/b2a0aa91`，身份为 wowf Build 70840、MapID 1。生产 LocalPathingApi 的世界坐标、地图坐标、首次未知起点高度三种查询均能到达贫瘠之地的约 Z=93.939 地面；显式 Z=-5.655 仍被拒绝，未放宽楼层保护。缓存本身没有重新烘焙或改写。

PathingAPI 与 BaoServer Release 构建通过。地图 POI 使用 Node 执行实际渲染函数验证类型、范围、标签与清理；未运行浏览器视觉验证。全体 464 个路线文件已核对原始高度一致性。未重启正在运行的服务，未进行游戏内跑图、拾取或死亡实测。
