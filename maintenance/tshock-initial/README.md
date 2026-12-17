# TShockAPI 初始库

适用 Terraria 1.4.6.2 版流光双服。tshock-city.sql 给主城，tshock-live.sql 给生存。各自只包含 TShock 初始结构与权限组。Users、世界区域、背包均为空。两个脚本均不删除旧表。

1. 在空目录用 SQLite 执行对应脚本，例如 sqlite3 -bail tshock.sqlite ".read tshock-live.sql"。
2. 用 PRAGMA integrity_check 和 SELECT count(*) FROM Users 确认结果分别为 ok 和 0。
3. 先停服并备份。只有新开服务器需要初始化时才替换目标服 config/TShockAPI/tshock.sqlite。已有玩家或现存联动数据时应单独设计迁移。SQLite 日志文件必须与原库一并归档。
4. 启动时插件会创建各自的附加表。外部 CustomPlayer MySQL、群绑定、白名单和共享世界单独维护。

## 权限与身份

普通组不含注册、登录、退出与改密指令。PGameAPI 1.0.6 通过 NewAccountLogin 调用原生校验。主城开启首次自动注册，已注册账号从入服密码框登录。普通权限从 guest 和 default 各继承一次。生存允许建造、物品传送和个人进度礼包。双方同意传送只授予申请、接受和拒绝。

生存服可在 TShockAPI 配置目录设置 city-groups.json。CityDatabase 指向主城 tshock.sqlite 绝对路径，Realm 为主城身份纪元，Administrators 是含 Id 和 Name 的数组。仅在已认证主城 ID、角色名、纪元、主城 Users 的 superadmin 身份和本地批准记录同时匹配时同步该身份。其他人默认使用 default。没有该配置时关闭高权限同步。每次进入生存重新核对，不复制主城口令到 SSC。

重置主城会重用数字 ID。必须同步轮换身份纪元，撤销旧管理员批准并重新核验绑定和 SSC 映射，避免继承前一批用户数据。若只重置生存库，旧地图的保护区域需要从备份核对恢复。
