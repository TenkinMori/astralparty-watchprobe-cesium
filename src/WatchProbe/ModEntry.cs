using System;
using System.Collections;
using System.IO;
using System.Text;
using CesiumLoader.SDK.Configuration;
using CesiumLoader.SDK.Mods;
using Core.Net;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UnityEngine;

namespace WatchProbe
{
    public static class ModEntry
    {
        public static void Main()
        {
            ModBase.Run(new WatchProbeController());
        }
    }

    /// <summary>
    /// 试验用探针：对「好友当前所在房间」直接发 WatchRefreshRoomStateC2S，看服务端是否肯把带
    /// WatchCode 的 Room 回给我们。只要拿到码就落盘，方便判断这条路是否可行。
    /// </summary>
    public sealed class WatchProbeController : ModBase
    {
        internal const string KeyFriend = "targetFriendId";
        internal const string KeyInterval = "probeSeconds";
        internal const string KeyAuto = "autoProbe";
        internal const string KeyRoomCode = "logInRoomCode";

        private const float ProbeTimeoutSeconds = 10f;

        private string _targetFriendId = "";
        private float _probeInterval = 6f;
        private bool _autoProbe = true;
        private bool _logInRoomCode = true;

        private WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate _ourRefresh;
        private WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate _ourJoin;
        private WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate _innerRefresh;
        private WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate _innerJoin;

        private float _nextInstallAt;
        private float _nextProbeAt;
        private float _nextRoomCodeAt;
        private float _nextNoFriendLogAt;

        private bool _probePending;
        private float _probeSentAt = -999f;
        private long _probeRoomId;
        private int _probeRoomServerId;

        private bool _found;
        private string _foundCode;

        private string _outDir;
        private string _lastInRoomCode;

        public override string Name { get { return "观战码探针"; } }
        public override string Version { get { return "1.0.0"; } }
        public override string Author { get { return "TenkinMori"; } }
        public override string Description
        {
            get { return "试验用探针：对好友所在房间发观战刷新，把回包里的观战码记到 mods/WatchProbe/out。"; }
        }

        public override void OnInitialize()
        {
            _ourRefresh = new WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate(OnRefreshS2C);
            _ourJoin = new WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate(OnJoinS2C);

            ReadConfig();
            PrepareOutDir();
            TryInstall();

            Emit("探针启动：目标好友=" + (_targetFriendId.Length == 0 ? "自动（第一个在对局的）" : _targetFriendId)
                + "，间隔 " + _probeInterval + "s，自动探测=" + (_autoProbe ? "开" : "关")
                + "，记录本机观战码=" + (_logInRoomCode ? "开" : "关"));
        }

        public override void OnConfigChanged()
        {
            ReadConfig();
            Emit("配置已更新：目标好友=" + (_targetFriendId.Length == 0 ? "自动" : _targetFriendId) + "，间隔 " + _probeInterval + "s");
        }

        public override void OnUpdate()
        {
            float now = Time.realtimeSinceStartup;

            if (now >= _nextInstallAt)
            {
                _nextInstallAt = now + 1f;
                TryInstall();
            }

            if (_probePending && now - _probeSentAt > ProbeTimeoutSeconds)
            {
                _probePending = false;
                Emit("超时：" + ProbeTimeoutSeconds + " 秒内没回包，room=" + _probeRoomId + "（可能服务端直接不理这条消息）");
            }

            if (_autoProbe && !_found && now >= _nextProbeAt)
            {
                _nextProbeAt = now + _probeInterval;
                Probe();
            }

            if (_logInRoomCode && now >= _nextRoomCodeAt)
            {
                _nextRoomCodeAt = now + 1f;
                LogInRoomCode();
            }
        }

        // ---------- 抓本机所在房间的观战码（只为拿几个样本看格式） ----------

        private void LogInRoomCode()
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.room == null) return;

                RoomInfo info = gm.room.curRoomInfo;
                string code = info == null ? null : info.watchCode;
                if (string.IsNullOrEmpty(code)) return;
                if (code == _lastInRoomCode) return;

                _lastInRoomCode = code;
                Emit("本机所在房间观战码=" + code + "（room=" + info.Id + "）");
            }
            catch (Exception)
            {
            }
        }

        // ---------- 探测 ----------

        private void Probe()
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.friend == null) return;

                FriendData target = PickTarget(gm.friend);
                if (target == null)
                {
                    if (Time.realtimeSinceStartup >= _nextNoFriendLogAt)
                    {
                        _nextNoFriendLogAt = Time.realtimeSinceStartup + 15f;
                        Emit("好友列表里暂时没有还在对局中的好友（先在游戏里打开好友列表刷新一下）");
                    }
                    return;
                }

                long roomId = target.roomInfo.roomId;
                int serverId = target.roomInfo.roomServerId;

                Emit("发 WatchRefreshRoomStateC2S → 好友 " + target.Nick + "(" + target.playerId + ") room=" + roomId + " server=" + serverId);

                _probePending = true;
                _probeSentAt = Time.realtimeSinceStartup;
                _probeRoomId = roomId;
                _probeRoomServerId = serverId;

                NetManager net = MonoSingletonProvider<NetManager>.inst;
                net.RPC.WatchRefreshRoomStateC2S.WatchRefreshRoomStateC2SCall(new WatchRefreshRoomStateC2S
                {
                    RoomId = roomId,
                    RoomServerId = serverId
                });
            }
            catch (Exception e)
            {
                Emit("发送失败：" + e.Message);
            }
        }

        private FriendData PickTarget(FriendLogic friends)
        {
            if (_targetFriendId.Length > 0)
            {
                long want;
                if (long.TryParse(_targetFriendId, out want) && want != 0)
                {
                    FriendData one;
                    if (friends.TryGetFriendData(want, out one) && one != null && one.roomInfo != null && one.roomInfo.roomId != 0)
                    {
                        return one;
                    }
                    return null;
                }
            }

            foreach (FriendData fd in friends.PlayersList)
            {
                if (fd != null && fd.roomInfo != null && fd.roomInfo.roomId != 0)
                {
                    return fd;
                }
            }

            return null;
        }

        // ---------- 回包 ----------

        private async UniTask OnRefreshS2C(WatchRefreshRoomStateS2C model, int errId, bool isDispatch)
        {
            bool ours = false;

            try
            {
                ours = _probePending && (Time.realtimeSinceStartup - _probeSentAt) < ProbeTimeoutSeconds + 2f;
                if (ours)
                {
                    _probePending = false;
                    Report(model, errId);
                }
            }
            catch (Exception e)
            {
                WarnOnce("解析观战刷新回包失败：" + e.Message);
            }

            // 不是我们的请求就交回给游戏自己的处理器，避免把正常观战弄坏。
            if (!ours && _innerRefresh != null && !ReferenceEquals(_innerRefresh, _ourRefresh))
            {
                try
                {
                    await _innerRefresh(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发观战刷新回包失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }

        private async UniTask OnJoinS2C(WatchJoinRoomS2C model, int errId, bool isDispatch)
        {
            try
            {
                if (model != null)
                {
                    Emit("回包 WatchJoinRoomS2C err=" + errId + " room=" + model.RoomId + " mapId=" + model.MapId
                        + " players=" + (model.Players == null ? 0 : model.Players.Count) + " watchCount=" + model.WatchCount);
                }
            }
            catch (Exception)
            {
            }

            if (_innerJoin != null && !ReferenceEquals(_innerJoin, _ourJoin))
            {
                try
                {
                    await _innerJoin(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发观战回包失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }

        private void Report(WatchRefreshRoomStateS2C model, int errId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("回包 WatchRefreshRoomStateS2C err=").Append(errId);
            sb.Append(" roomId=").Append(model == null ? 0 : model.RoomId);
            sb.Append(" 请求room=").Append(_probeRoomId);

            Room room = model == null ? null : model.Room;
            if (room == null)
            {
                sb.Append(" Room=null");
                Emit(sb.ToString());
                return;
            }

            sb.Append(" name=[").Append(room.Name).Append("]");
            sb.Append(" state=").Append(room.State);
            sb.Append(" mapId=").Append(room.MapId);
            sb.Append(" mapIndex=").Append(room.MapIndex);
            sb.Append(" round=").Append(room.Round);
            sb.Append(" players=").Append(room.Players == null ? 0 : room.Players.Count);
            sb.Append(" watchPlayers=").Append(room.WatchPlayers == null ? 0 : room.WatchPlayers.Count);
            sb.Append(" steamLobby=").Append(room.SteamLobbyId);
            sb.Append(" server=").Append(room.RoomServerId);
            sb.Append(" watchCode=[").Append(room.WatchCode).Append("]");

            Emit(sb.ToString());

            if (errId == 0 && !string.IsNullOrEmpty(room.WatchCode) && !_found)
            {
                _found = true;
                _foundCode = room.WatchCode;
                Emit("★ 成功：服务端把观战码回给我们了 —— " + room.WatchCode + "（好友房间 " + _probeRoomId + "，房间 " + room.Id + "）");
                WriteFile("watchcode-" + room.Id + ".txt", room.WatchCode);
            }
            else if (!string.IsNullOrEmpty(room.WatchCode))
            {
                Emit("拿到观战码：" + room.WatchCode + "（房间 " + room.Id + "）");
            }
        }

        // ---------- 安装回包钩子 ----------

        private void TryInstall()
        {
            try
            {
                NetManager net = MonoSingletonProvider<NetManager>.inst;
                if (net == null || net.RPC == null) return;

                WatchRefreshRoomStateS2CRPC refresh = net.RPC.WatchRefreshRoomStateS2C;
                if (refresh != null && !ReferenceEquals(refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync, _ourRefresh))
                {
                    WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate cur = refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync;
                    if (cur != null && !ReferenceEquals(cur, _ourRefresh))
                    {
                        _innerRefresh = cur;
                    }
                    refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync = _ourRefresh;
                }

                WatchJoinRoomS2CRPC join = net.RPC.WatchJoinRoomS2C;
                if (join != null && !ReferenceEquals(join.OnWatchJoinRoomS2CServerCallBackAsync, _ourJoin))
                {
                    WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate cur = join.OnWatchJoinRoomS2CServerCallBackAsync;
                    if (cur != null && !ReferenceEquals(cur, _ourJoin))
                    {
                        _innerJoin = cur;
                    }
                    join.OnWatchJoinRoomS2CServerCallBackAsync = _ourJoin;
                }
            }
            catch (Exception e)
            {
                WarnOnce("安装回包钩子失败：" + e.Message);
            }
        }

        // ---------- 配置 / 输出 ----------

        private void ReadConfig()
        {
            ModConfig cfg = Config;
            if (cfg == null)
            {
                return;
            }

            bool changed = cfg.SetDefault(KeyFriend, "", ConfigDoc.Of(
                "要探测的好友 SteamID，留空 = 自动挑第一个还在对局中的好友。",
                "要探測的好友 SteamID，留空 = 自動挑第一個還在對局中的好友。",
                "SteamID of the friend to probe. Empty = pick the first friend currently in a match.",
                "調べるフレンドの SteamID。空 = 対戦中のフレンドを自動で選ぶ。"));
            changed |= cfg.SetDefault(KeyInterval, 6, ConfigDoc.Of(
                "两次探测之间隔几秒。",
                "兩次探測之間隔幾秒。",
                "Seconds between probes.",
                "プローブ間隔（秒）。"));
            changed |= cfg.SetDefault(KeyAuto, true, ConfigDoc.Of(
                "是否自动探测。关掉后只记录本机所在房间的观战码。",
                "是否自動探測。關掉後只記錄本機所在房間的觀戰碼。",
                "Whether to probe automatically.",
                "自動プローブするか。"));
            changed |= cfg.SetDefault(KeyRoomCode, true, ConfigDoc.Of(
                "是否顺手把本机所在房间的观战码也记下来（只用于看码的格式）。",
                "是否順手把本機所在房間的觀戰碼也記下來。",
                "Also log the watch code of the room you are currently in.",
                "自分がいるルームの観戦コードも記録する。"));

            if (changed)
            {
                cfg.SaveIfDirty();
            }

            _targetFriendId = cfg.GetString(KeyFriend, "");
            if (_targetFriendId == null) _targetFriendId = "";
            _targetFriendId = _targetFriendId.Trim();

            _probeInterval = cfg.GetFloat(KeyInterval, 6f);
            if (_probeInterval < 2f) _probeInterval = 2f;
            if (_probeInterval > 120f) _probeInterval = 120f;

            _autoProbe = cfg.GetBool(KeyAuto, true);
            _logInRoomCode = cfg.GetBool(KeyRoomCode, true);
        }

        private void PrepareOutDir()
        {
            try
            {
                string root = null;
                if (Context != null && Context.Directory != null)
                {
                    root = Context.Directory.ToString();
                }
                if (string.IsNullOrEmpty(root))
                {
                    root = Path.Combine(Directory.GetCurrentDirectory(), "mods", "WatchProbe");
                }

                _outDir = Path.Combine(root, "out");
                Directory.CreateDirectory(_outDir);
            }
            catch (Exception e)
            {
                _outDir = null;
                Log.Warn("建立输出目录失败：" + e.Message);
            }
        }

        private void Emit(string line)
        {
            try
            {
                Log.Info(line);
            }
            catch (Exception)
            {
            }

            if (_outDir == null) return;

            try
            {
                File.AppendAllText(Path.Combine(_outDir, "watchprobe.txt"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + line + "\r\n",
                    new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        private void WriteFile(string name, string text)
        {
            if (_outDir == null) return;
            try
            {
                File.WriteAllText(Path.Combine(_outDir, name), text, new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        private int _warnCount;

        private void WarnOnce(string message)
        {
            if (_warnCount++ > 5) return;
            try
            {
                Log.Warn(message);
            }
            catch (Exception)
            {
            }
        }
    }
}
