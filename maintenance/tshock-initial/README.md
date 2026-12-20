# TShockAPI 三服初始库

适用 UTSL 1.4.6.2、TShockAPI 6.2.1。SQL 与 SQLite 两种格式内容相同。新开服直接复制 SQLite，或者用 SQL 在空库中创建。库中没有玩家、登录凭据、账号纪元值、背包、私人领地和领取记录。

| 文件 | 适用实例 | 模板内容 |
| --- | --- | --- |
| tshock-city.sqlite / .sql | 流光城 | 9 个权限组，保留公开 Warp「流光城区」，世界 ID 1444941776，坐标 4308、485 |
| tshock-live.sqlite / .sql | 生存、苍穹 RPG | 9 个权限组，空账号映射表、空赞助领取表。各服独立复制，不能共用同一个运行文件 |

## 权限与账号

- 普通权限沿用 guest → default → vip → newadmin → admin → trustedadmin → owner。insecure-guest 和机器人服务组独立。superadmin 由 TShock 管理，不作为新用户默认组。
- 两类 default 均可使用 Warp、密语、回家、回出生点、申请和回应 TPA。子服保留建造、召唤、海螺、虫洞和 bag.use。未给普通组发放 bag.admin、通用控制台或 SSC 豁免。
- 主城 pigeon-bot-rest 沿用账号查询、绑定核验、改密、pgameapi.query、custom.rest.staff、pgameapi.moderate。子服 pigeonbotquery 只有 pgameapi.query、custom.rest.sync、pgameapi.moderate。服务组不分给玩家。
- 身份岗位、赞助和 RPG 权限继续按各插件配置处理。新开主城须独立初始化身份纪元、核准管理员并核对绑定，不能沿用其他主城的身份。更换地图时重查 Warp 的世界 ID 和坐标，按本服地图另行设置保护区。

## 保留账号的重置

**直接覆盖现役数据库会丢失账号和保护区。** 现役三服应先关闭入口、确认无人、正常保存停机、完整备份并校验。离线工具只在指定的新目录中生成候选文件，不操作运行中的服务，不替换原库。

使用 .NET 9，在本目录执行。将路径换成实际的备份目录和空闲目标路径。生成模板时先把两份 SQL 放入空目录，已有 SQLite 同名文件时不覆盖。

```text
dotnet run --project OfflineReset -- build <模板目录>
dotnet run --project OfflineReset -- stage <模板目录> <备份中的服务器配置目录> <全新候选目录>
dotnet run --project OfflineReset -- verify <模板目录> <备份中的服务器配置目录> <候选目录>
```

- 工具按 0.PigeonGame、1.PigeonLive、2.PigeonRPG 下的 config/TShockAPI 读取离线快照。保留 Users 所有列、自增序号、主城身份纪元和设备核验、子服账号映射、区域与封禁。账号或组与模板不兼容、映射错位、源库存在未知表、SQLite 日志未归档等情况会停止。
- 旧账号仅保留 Users 而丢掉映射会导致同名入服失败。仅删除 tsCharacter 也会导致旧账号跨服恢复失败。每个账号按本服 sscconfig.json 的生命、魔力和初始清单重建 350 格，清除旧装备、床点和角色进度，保留主城非 SSC、子服 SSC。离线备份和候选含真实账号数据，绝不能放入初始库目录或提交 Git。
- 子服清空 PlayerRewardClaim 和 ProgressBag.zh-CN.json 的已领取玩家。保留 80 份礼包和原领取条件，包括 57 份各 99 铁锭的环境、事件等礼包。苍穹新手礼包将超亮头盔 4008 换成矿工头盔 88。生存保持 4008。初始雷达 3084 不改。
- 验证后按实例替换三份 tshock.sqlite 与两份 ProgressBag.zh-CN.json。保持入口关闭，确认三服九图、账号核验、数据库和机器人正常后再开放。失败时停服，恢复同一批次备份的数据库、领取文件和模板。不得把旧日志文件配到新库。
- 不重置地图、房屋、世界进度、时间锁、独立 PigeonRPG.sqlite、CGive.sqlite、CustomPlayer MySQL、维度或机器人数据。已满足条件的多个礼包可以再次领取。
