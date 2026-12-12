# 观战码探针 WatchProbe

CesiumLoader 试验插件，用来验证一件事：**能不能只凭好友所在的房间号，向服务端要一份房间状态回包，从而拿到那局的观战码。**

这是个探针，不是功能插件。它不改变游戏里的任何东西，只发一条 `WatchRefreshRoomStateC2S` 然后把回包原样记下来。

## 它做什么

游戏里本来就有一条「观战刷新」协议，客户端请求时会带上自己的房间号，服务端回一个带 `WatchCode`（观战码）的 `Room`。插件把请求里的房间号替换成**好友当前房间**的号，看服务端是否照回。

- 回包里 `watchCode` 非空 → 这条路通，以后可以做「一键看好友对局」。
- 回 `errId` 报错、`Room` 为空、或 10 秒没有回包 → 服务端校验了「必须是本人在房间里」，这条路需要更多条件。

## 装与不装

把 `WatchProbe` 文件夹放进 `AstralParty_ModLoader/mods/`（加载器 4.x 是 `mods/WatchProbe`，自带 config.json 生成）。

启动游戏后插件自动开始：

1. 每秒看一眼自己所在房间的观战码，换房间时记一条（只为看码的格式）。
2. 每 6 秒挑一个「正在对局中」的好友，向服务端要他的房间状态。
3. 结果同时写进游戏日志与本目录下的 `out/watchprobe.txt`；拿到码会额外写一份 `out/watchcode-<房间号>.txt`。

> 好友列表是登录后加载的，所以**先在游戏里打开一次好友列表**，插件才看得到谁在对局里。

## 配置

| 键 | 默认 | 说明 |
|---|---|---|
| `targetFriendId` | 空 | 指定好友的 SteamID；留空则自动挑第一个还在对局中的好友 |
| `probeSeconds` | 6 | 两次探测之间隔几秒（2–120） |
| `autoProbe` | true | 关掉后只记录自己房间的观战码，不再探测 |
| `logInRoomCode` | true | 是否顺手记录自己所在房间的观战码 |

配置路径：加载器 4.x 为 `mods/WatchProbe/config.json`，3.x 为 `configs/WatchProbe.json`。改完重启游戏生效。

## 怎么读结果

`out/watchprobe.txt` 里每行一个时间戳：

- `本机所在房间观战码=XXXX` — 只是样本。
- `发 WatchRefreshRoomStateC2S → 好友 X(...) room=N server=M` — 发出去了。
- `回包 WatchRefreshRoomStateS2C err=0 roomId=... watchCode=[...]` — 服务端回了，看 `err` 与 `watchCode`。
- `超时：10 秒内没回包` — 服务端直接不理。
- `★ 成功：服务端把观战码回给我们了` — 结论性一行。

## 安全性

插件只读取房间/好友信息、发一条游戏本来就有的协议，并把自己这条的回包吞掉不交给游戏处理器（游戏自己的观战逻辑照常工作）。想停就在加载器里关掉它。

## 许可

MIT。
