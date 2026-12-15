using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using CesiumLoader.SDK.Configuration;
using CesiumLoader.SDK.Mods;
using Core.Net;
using Core.Scene;
using Cysharp.Threading.Tasks;
using FairyGUI;
using GameLogic;
using party.model;
using party.protocol;
using Tools;
using UI;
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
    /// 观战助手：房间列表里已经开局的房间，点「加入」直接进观战。
    /// 房间是否已开局靠 WatchRefreshRoomStateC2S 探测（服务端会把带观战码的 Room 回给我们），
    /// 拿到码以后走官方观战链路：WatchJoinRoomC2S -> RoomHero 面板 -> WatchRefreshRoomStateC2S。
    /// </summary>
    public sealed class WatchProbeController : ModBase
    {
        /// <summary>
        /// 读 Unity 时钟的唯一入口。CESIUM004：Unity ECall 在 JIT 期抛的异常无法被同方法的 try/catch 捕获，
        /// 所以把它拆进独立的 NoInlining 方法，任何 try 块里都只调用这里。
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float Now()
        {
            return Time.realtimeSinceStartup;
        }

        // ---------------- 配置键 ----------------
        private const string KeyFriend = "targetFriendId";
        private const string KeyInterval = "probeSeconds";
        private const string KeyAuto = "autoProbe";
        private const string KeyRoomCode = "logInRoomCode";
        private const string KeyWatchFromList = "watchFromRoomList";
        private const string KeyVerbose = "verboseLog";

        // ---------------- 常量 ----------------
        private const float ProbeTimeoutSeconds = 8f;
        private const float ClickProbeTimeoutSeconds = 2.5f;
        // 探测结论的有效期：超过这么久，之前「探过但没开局」或「已开局」的缓存都不再可信，点加入时重新探一次
        private const float ProbeFreshSeconds = 3f;
        // 同一房间两次探测的最短间隔，避免连点刷包
        private const float ProbeRetrySeconds = 2f;
        private const float AwaitingExpireSeconds = 60f;
        private const float ScanIntervalSeconds = 0.25f;
        private const float HookCheckSeconds = 0.5f;
        private const float FriendProbeTimeoutSeconds = 10f;
        private const float SpectateLockSeconds = 90f;
        private const float DeferredClickMaxAge = 3.5f;
        private const float SpectateEnterWindowSeconds = 120f;

        private const int PendingNone = 0;
        private const int PendingList = 1;
        private const int PendingFriend = 2;

        // ---------------- 配置值 ----------------
        private string _targetFriendId = "";
        private float _probeInterval = 6f;
        private bool _autoProbe = false;
        private bool _logInRoomCode = true;
        private bool _watchFromList = true;
        private bool _verbose;

        // ---------------- 回包钩子 ----------------
        private WatchRefreshRoomStateS2CRPC _refreshRpc;
        private WatchJoinRoomS2CRPC _joinRpc;
        private WatchExitRoomS2CRPC _exitRpc;
        private RoundStartS2CRPC _roundStartRpc;
        private WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate _ourRefresh;
        private WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate _ourJoin;
        private WatchExitRoomS2CRPC.OnWatchExitRoomS2CServerDelegate _ourExit;
        private RoundStartS2CRPC.OnRoundStartS2CServerDelegate _ourRoundStart;
        private WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate _prevRefresh;
        private WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate _prevJoin;
        private WatchExitRoomS2CRPC.OnWatchExitRoomS2CServerDelegate _prevExit;
        private RoundStartS2CRPC.OnRoundStartS2CServerDelegate _prevRoundStart;
        private Delegate _lastSeenRefresh;
        private Delegate _lastSeenJoin;
        private Delegate _lastSeenExit;
        private Delegate _lastSeenRoundStart;
        // ---------------- 计时 ----------------
        private float _nextInstallAt;
        private float _nextScanAt;
        private float _nextHookCheckAt;
        private float _nextFriendProbeAt;
        private float _nextRoomCodeAt;
        private float _nextNoFriendLogAt;

        // ---------------- 在途探测 ----------------
        private int _pendingKind = PendingNone;
        private long _pendingRoom;
        private int _pendingServer;
        private float _pendingAt = -999f;

        private readonly Dictionary<long, float> _awaiting = new Dictionary<long, float>();
        private readonly Dictionary<long, RoomProbeState> _rooms = new Dictionary<long, RoomProbeState>();

        // ---------------- 点击后等探测回包（点一下才探，不再扫全列表） ----------------
        private System.Action _deferredAction;
        private long _deferredRoom;
        private float _deferredAt = -999f;

        // ---------------- 退出观战（失败兜底） ----------------
        private float _lastExitAt = -999f;
        private float _nextRoundStartWarnAt;

        private int _droppedRoundStarts;
        private long _awaitSpectateRoomId;
        private float _awaitSpectateAt;

        // ---------------- 好友探针（旧调试功能） ----------------
        private bool _found;
        private string _foundCode;

        // ---------------- 房间列表点击接管 ----------------
        private RoomListPanel _hookedPanel;
        private UIRoomListPanel _hookedUi;
        private EventCallback1 _ourClickListener;
        private EventCallback1 _origClickListener;

        private float _spectateAt = -999f;
        private float _spectateEnterAt = -999f;
        private bool _spectatePending;

        // ---------------- 好友列表点击接管 ----------------
        private FriendPanel _friendPanel;
        private UIFriendPanel _friendUi;
        private GList _friendList;
        private ListItemRenderer _friendOrigRenderer;
        private ListItemRenderer _friendItemRenderer;
        private bool _friendHookLogged;
        private readonly Dictionary<EventListener, FriendClickMark> _friendMarks = new Dictionary<EventListener, FriendClickMark>();

        // ---------------- 输出 ----------------
        private int _diagGen;

        private string _outDir;
        private string _lastInRoomCode;
        private int _warnCount;

        private static readonly FieldInfo ListenerBridgeField = FindField(typeof(EventListener), "_bridge");
        private static FieldInfo Callback0Field;

        public override string Name { get { return "观战助手"; } }
        public override string Version { get { return "2.9.3"; } }
        public override string Author { get { return "TenkinMori"; } }
        public override string Description
        {
            get { return "房间里已经开局的对局，点「加入」直接进观战（房间列表和好友列表都行）。"; }
        }

        // =====================================================================
        // 生命周期
        // =====================================================================

        public override void OnInitialize()
        {
            _ourClickListener = new EventCallback1(OnRoomListClick);
            _friendItemRenderer = new ListItemRenderer(OnFriendItemRendered);

            ReadConfig();
            PrepareOutDir();
            TryInstall();

            Emit("观战助手启动：已开局房间点加入→观战=" + (_watchFromList ? "开" : "关")
                + "（房间列表 + 好友列表），好友探针=" + (_autoProbe ? "开" : "关"));
        }

        public override void OnUnload()
        {
            try
            {
                if (_refreshRpc != null && ReferenceEquals(_refreshRpc.OnWatchRefreshRoomStateS2CServerCallBackAsync, _ourRefresh))
                {
                    _refreshRpc.OnWatchRefreshRoomStateS2CServerCallBackAsync = _prevRefresh;
                }
                if (_joinRpc != null && ReferenceEquals(_joinRpc.OnWatchJoinRoomS2CServerCallBackAsync, _ourJoin))
                {
                    _joinRpc.OnWatchJoinRoomS2CServerCallBackAsync = _prevJoin;
                }
                if (_exitRpc != null && ReferenceEquals(_exitRpc.OnWatchExitRoomS2CServerCallBackAsync, _ourExit))
                {
                    _exitRpc.OnWatchExitRoomS2CServerCallBackAsync = _prevExit;
                }
                if (_roundStartRpc != null && ReferenceEquals(_roundStartRpc.OnRoundStartS2CServerCallBackAsync, _ourRoundStart))
                {
                    _roundStartRpc.OnRoundStartS2CServerCallBackAsync = _prevRoundStart;
                }
            }
            catch (Exception)
            {
            }
            _refreshRpc = null;
            _joinRpc = null;
            _exitRpc = null;
            _roundStartRpc = null;
            _ourRefresh = null;
            _ourJoin = null;
            _ourExit = null;
            _ourRoundStart = null;
            _prevRefresh = null;
            _prevJoin = null;
            _prevExit = null;
            _prevRoundStart = null;
            _lastSeenRefresh = null;
            _lastSeenJoin = null;
            _lastSeenExit = null;
            _lastSeenRoundStart = null;
        }

        public override void OnConfigChanged()
        {
            ReadConfig();
            Emit("配置已更新：已开局房间点加入→观战=" + (_watchFromList ? "开" : "关"));
        }

        public override void OnUpdate()
        {
            float now = Now();

            if (_spectateEnterAt > 0f && InBattleSceneNow())
            {
                _spectateEnterAt = -999f;
            }

            if (_awaitSpectateRoomId != 0 && now - _awaitSpectateAt > 20f)
            {
                long lost = _awaitSpectateRoomId;
                _awaitSpectateRoomId = 0;
                SetPushRelease(false, "观战刷新超时");
                Emit("观战刷新回包 20 秒没到（房间 " + lost + "），放弃进对局");
                ShowTip(11079);
            }

            if (now >= _nextInstallAt)
            {
                _nextInstallAt = now + 2f;
                TryInstall();
            }

            if (now >= _nextScanAt)
            {
                _nextScanAt = now + ScanIntervalSeconds;
                TickRoomList(now);
                TickFriendList(now);
                ExpireAwaiting(now);
            }

            if (_pendingKind == PendingList && now - _pendingAt > ProbeTimeoutSeconds)
            {
                RoomProbeState st = GetState(_pendingRoom);
                st.LastProbeAt = now;
                Emit("探测超时：房间 " + _pendingRoom + "（服务端没回，先按未开局处理）");
                ClearPending();
            }

            if (_pendingKind == PendingFriend && now - _pendingAt > FriendProbeTimeoutSeconds)
            {
                long room = _pendingRoom;
                ClearPending();
                Emit("超时：" + FriendProbeTimeoutSeconds + " 秒内没回包，room=" + room);
            }

            if (_autoProbe && !_found && _pendingKind == PendingNone && now >= _nextFriendProbeAt)
            {
                _nextFriendProbeAt = now + _probeInterval;
                ProbeFriendRoom();
            }

            if (_logInRoomCode && now >= _nextRoomCodeAt)
            {
                _nextRoomCodeAt = now + 1f;
                LogInRoomCode();
            }
        }

        // =====================================================================
        // 房间列表：扫描 / 角标 / 点加入接管
        // =====================================================================

        private void TickRoomList(float now)
        {
            if (!_watchFromList)
            {
                return;
            }

            try
            {
                UIManager uim = SimpleSingletonProvider<UIManager>.inst;
                if (uim == null)
                {
                    return;
                }

                RoomListPanel panel = uim.currentPanel as RoomListPanel;
                if (panel == null || !panel.IsOpen())
                {
                    return;
                }

                // 回到房间列表说明观战已经结束（或者失败回来了），解除探测封锁
                ReleaseSpectateLock();

                UIRoomListPanel ui = panel.UIObject;
                if (ui == null || ui.list_Room == null)
                {
                    return;
                }

                if (now >= _nextHookCheckAt)
                {
                    _nextHookCheckAt = now + HookCheckSeconds;
                    EnsureClickHook(panel, ui);
                }

                // 只在玩家真的点了某个房间时才探那一个房间（见 TrySpectateFromClick）。
                // 早先的做法是每 12 秒把所有房间挨个探一遍，服务端会把我们登记成这些房间的观众，
                // 于是整局的对局推送持续灌进来，而客户端不在对局里，官方处理推送时会永久等待，
                // 直接把推送队列卡死（表现为游戏卡住、后续所有消息不再处理）。
                TickDeferredClick(now);
            }
            catch (Exception e)
            {
                WarnOnce("扫描房间列表失败：" + e.Message);
            }
        }

        // =====================================================================
        // 好友列表：好友「加入房间」按钮改成「已开局就进观战」
        // =====================================================================

        private void TickFriendList(float now)
        {
            if (!_watchFromList)
            {
                return;
            }

            try
            {
                UIManager uim = SimpleSingletonProvider<UIManager>.inst;
                if (uim == null)
                {
                    return;
                }

                FriendPanel panel = uim.currentPanel as FriendPanel;
                if (panel == null || !panel.IsOpen())
                {
                    return;
                }

                // 回到好友列表同样说明观战已经结束（或者失败回来了）
                ReleaseSpectateLock();

                EnsureFriendHook(panel, panel.UIObject);
            }
            catch (Exception e)
            {
                WarnOnce("扫描好友列表失败：" + e.Message);
            }
        }

        private void EnsureFriendHook(FriendPanel panel, UIFriendPanel ui)
        {
            if (ui == null || ui.com_Friends == null)
            {
                return;
            }

            GList list = ui.com_Friends.list_Friends;
            if (list == null || ListenerBridgeField == null || _friendItemRenderer == null)
            {
                return;
            }

            if (!ReferenceEquals(panel, _friendPanel))
            {
                if (_friendPanel != null)
                {
                    try
                    {
                        _friendPanel.onShown.RemoveListener(OnFriendListShown);
                    }
                    catch (Exception)
                    {
                    }
                }
                _friendPanel = panel;
                try
                {
                    panel.onShown.AddListener(OnFriendListShown);
                }
                catch (Exception)
                {
                }
            }
            _friendUi = ui;

            if (!ReferenceEquals(list, _friendList) || !ReferenceEquals(list.itemRenderer, _friendItemRenderer))
            {
                // 游戏在 AddEvent 里每次 Show 都会重设 itemRenderer（FriendPanel.cs:66），这里再包一层
                ListItemRenderer cur = list.itemRenderer;
                if (!ReferenceEquals(cur, _friendItemRenderer))
                {
                    _friendOrigRenderer = cur;
                }
                if (!ReferenceEquals(list, _friendList))
                {
                    _friendMarks.Clear();
                }
                _friendList = list;
                list.itemRenderer = _friendItemRenderer;

                if (!_friendHookLogged)
                {
                    _friendHookLogged = true;
                    Emit("已接管好友列表的「加入房间」：好友在对局中时点它直接进观战");
                }
            }

            // 面板刚打开时列表已经渲染完、不会重新走渲染器，这里把现有行补挂一次
            int count = list.numChildren;
            for (int i = 0; i < count; i++)
            {
                GObject child = list.GetChildAt(i);
                if (child == null)
                {
                    continue;
                }
                int itemIndex = i;
                try
                {
                    itemIndex = list.ChildIndexToItemIndex(i);
                }
                catch (Exception)
                {
                }
                if (itemIndex < 0)
                {
                    continue;
                }
                AttachFriendClick(itemIndex, child);
            }
        }

        private void OnFriendListShown()
        {
            try
            {
                FriendPanel panel = _friendPanel;
                if (panel != null)
                {
                    EnsureFriendHook(panel, panel.UIObject);
                }
            }
            catch (Exception)
            {
            }
        }

        private void OnFriendItemRendered(int index, GObject item)
        {
            try
            {
                if (_friendOrigRenderer != null)
                {
                    _friendOrigRenderer(index, item);
                }
            }
            catch (Exception e)
            {
                WarnOnce("好友列表原本的行渲染失败：" + e.Message);
            }

            try
            {
                AttachFriendClick(index, item);
            }
            catch (Exception e)
            {
                WarnOnce("接管好友行失败：" + e.Message);
            }
        }

        private void AttachFriendClick(int itemIndex, GObject item)
        {
            UIFriend_Com_FriendItem fi = item as UIFriend_Com_FriendItem;
            if (fi == null)
            {
                return;
            }

            UIFriend_Button_FriendLabel label = fi.btn_PlayerLabel;
            if (label == null || label.btn_FriendStatus == null)
            {
                return;
            }

            EventListener el = label.btn_FriendStatus.onClick;
            if (el == null)
            {
                return;
            }

            object bridge = ListenerBridgeField.GetValue(el);
            if (bridge == null)
            {
                return;
            }

            if (Callback0Field == null)
            {
                Callback0Field = bridge.GetType().GetField("_callback0", BindingFlags.Instance | BindingFlags.NonPublic);
            }
            if (Callback0Field == null)
            {
                return;
            }

            EventCallback0 chain = (EventCallback0)Callback0Field.GetValue(bridge);

            FriendClickMark mark;
            if (_friendMarks.TryGetValue(el, out mark) && ReferenceEquals(chain == null ? null : chain.Target, mark))
            {
                // 还是我们挂的那一层：只更新它认的好友
                mark.PlayerId = FriendIdAt(itemIndex);
                return;
            }

            _friendMarks.Remove(el);
            if (chain == null)
            {
                // 好友不在房间里，游戏没挂处理（FriendPanel.cs:292-298），别管
                return;
            }

            long playerId = FriendIdAt(itemIndex);
            if (playerId == 0)
            {
                return;
            }

            FriendClickMark fresh = new FriendClickMark();
            fresh.PlayerId = playerId;
            fresh.Fallback = chain;
            fresh.Callback = delegate
            {
                HandleFriendJoinClick(fresh.PlayerId, fresh.Fallback);
            };

            Callback0Field.SetValue(bridge, new EventCallback0(fresh.Invoke));
            _friendMarks[el] = fresh;
        }

        private long FriendIdAt(int itemIndex)
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.friend == null)
                {
                    return 0;
                }
                IList<long> ids = gm.friend.FriendList;
                if (ids == null || itemIndex < 0 || itemIndex >= ids.Count)
                {
                    return 0;
                }
                return ids[itemIndex];
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private void HandleFriendJoinClick(long playerId, EventCallback0 fallback)
        {
            try
            {
                if (!_watchFromList)
                {
                    CallFriendFallback(fallback);
                    return;
                }

                float now = Now();
                if (_spectatePending || now - _spectateAt < SpectateLockSeconds)
                {
                    // 正在进观战，别叠加第二次
                    return;
                }

                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.friend == null)
                {
                    CallFriendFallback(fallback);
                    return;
                }

                FriendData fd;
                if (!gm.friend.TryGetFriendData(playerId, out fd) || fd == null || fd.roomInfo == null)
                {
                    // 拿不到房间信息（好友刚离开房间等）：不能吞掉这次点击，交回游戏原本的「加入房间」逻辑
                    CallFriendFallback(fallback);
                    return;
                }

                long roomId = fd.roomInfo.roomId;
                int serverId = fd.roomInfo.roomServerId;
                if (roomId == 0)
                {
                    return;
                }

                RoomProbeState st = GetState(roomId);
                bool fresh = now - st.LastProbeAt < ProbeFreshSeconds;
                if (fresh && st.Started && !string.IsNullOrEmpty(st.WatchCode))
                {
                    Emit("好友 " + playerId + " 的房间 " + roomId + " 已开局（第 " + st.Round + " 回合），直接进观战");
                    PlaySpectate(st);
                    return;
                }

                if (fresh && st.Probed)
                {
                    // 最近刚探明确实没开局：交回游戏原本的「加入房间」
                    CallFriendFallback(fallback);
                    return;
                }

                _deferredAction = delegate
                {
                    CallFriendFallback(fallback);
                };
                _deferredRoom = roomId;
                _deferredAt = now;

                if (now - st.LastProbeAt > ProbeRetrySeconds)
                {
                    st.LastProbeAt = now;
                    SendRefresh(roomId, serverId, PendingList);
                }

                Emit("好友房间 " + roomId + " 是否开局未知，先探一次（约 0.1~2 秒）再决定");
            }
            catch (Exception e)
            {
                WarnOnce("处理好友「加入房间」失败：" + e.Message);
                CallFriendFallback(fallback);
            }
        }

        private void CallFriendFallback(EventCallback0 fallback)
        {
            if (fallback == null)
            {
                return;
            }
            try
            {
                fallback();
            }
            catch (Exception e)
            {
                WarnOnce("调用游戏原本的好友加入逻辑失败：" + e.Message);
            }
        }

        private void ReleaseSpectateLock()
        {
            if (_spectatePending)
            {
                return;
            }
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm != null && gm.battle != null && gm.battle.clientFinishReady)
                {
                    // 已经在观战的对局里，别解锁
                    return;
                }
            }
            catch (Exception)
            {
            }
            _spectateAt = -999f;
        }

        /// <summary>
        /// 挂在好友行「加入房间」上的那层包装：把游戏原本的委托留着，探测完再决定调不调它。
        /// </summary>
        private sealed class FriendClickMark
        {
            public long PlayerId;
            public EventCallback0 Fallback;
            public System.Action Callback;

            public void Invoke()
            {
                System.Action action = Callback;
                if (action != null)
                {
                    action();
                }
            }
        }

        private static long RoomIdOf(UIRoomList_Item_Button item)
        {
            try
            {
                object data = item.data;
                if (data == null)
                {
                    return 0;
                }
                if (data is long)
                {
                    return (long)data;
                }
                return Convert.ToInt64(data);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        // =====================================================================
        // 点击接管（把游戏的 DoubleListItem 从 onClickItem 链里摘掉，自己决定走观战还是原逻辑）
        // =====================================================================

        private void EnsureClickHook(RoomListPanel panel, UIRoomListPanel ui)
        {
            try
            {
                if (!ReferenceEquals(_hookedPanel, panel) || !ReferenceEquals(_hookedUi, ui))
                {
                    ReleaseHook();
                    _hookedPanel = panel;
                    _hookedUi = ui;
                    _origClickListener = FindGameClickDelegate(panel);
                    try
                    {
                        panel.onShown.AddListener(OnRoomListShown);
                    }
                    catch (Exception)
                    {
                    }
                }

                EnsureClickChain();
            }
            catch (Exception e)
            {
                WarnOnce("接管房间列表点击失败：" + e.Message);
            }
        }

        private void ReleaseHook()
        {
            if (_hookedPanel != null)
            {
                try
                {
                    _hookedPanel.onShown.RemoveListener(OnRoomListShown);
                }
                catch (Exception)
                {
                }
            }
            _hookedPanel = null;
            _hookedUi = null;
            _origClickListener = null;
        }

        private void OnRoomListShown()
        {
            // 面板每次 Show 都会重新 AddEvent（把游戏的处理挂回来），这里立刻再摘一次
            try
            {
                EnsureClickChain();
            }
            catch (Exception)
            {
            }
        }

        private void EnsureClickChain()
        {
            UIRoomListPanel ui = _hookedUi;
            if (ui == null || ui.list_Room == null)
            {
                return;
            }

            GList list = ui.list_Room;
            EventListener listener = list.onClickItem;
            if (listener == null)
            {
                return;
            }

            if (ListenerBridgeField == null)
            {
                return;
            }

            object bridge = ListenerBridgeField.GetValue(listener);
            if (bridge == null)
            {
                return;
            }

            FieldInfo callbackField = bridge.GetType().GetField("_callback1", BindingFlags.Instance | BindingFlags.NonPublic);
            if (callbackField == null)
            {
                return;
            }

            EventCallback1 chain = (EventCallback1)callbackField.GetValue(bridge);
            EventCallback1 next = chain;

            if (_origClickListener != null && ContainsDelegate(next, _origClickListener))
            {
                next = (EventCallback1)Delegate.Remove(next, _origClickListener);
            }

            if (!ContainsDelegate(next, _ourClickListener))
            {
                next = (EventCallback1)Delegate.Combine(next, _ourClickListener);
            }

            if (!ReferenceEquals(next, chain))
            {
                callbackField.SetValue(bridge, next);
            }
        }

        private static EventCallback1 FindGameClickDelegate(RoomListPanel panel)
        {
            try
            {
                MethodInfo mi = typeof(RoomListPanel).GetMethod("DoubleListItem",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (mi == null)
                {
                    return null;
                }
                return (EventCallback1)Delegate.CreateDelegate(typeof(EventCallback1), panel, mi);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool ContainsDelegate(Delegate chain, Delegate target)
        {
            if (chain == null || target == null)
            {
                return false;
            }
            Delegate[] list = chain.GetInvocationList();
            for (int i = 0; i < list.Length; i++)
            {
                if (list[i] == target)
                {
                    return true;
                }
            }
            return false;
        }

        private void OnRoomListClick(EventContext context)
        {
            bool handled = false;
            try
            {
                handled = TrySpectateFromClick(context);
            }
            catch (Exception e)
            {
                WarnOnce("处理房间列表点击失败：" + e.Message);
            }

            if (!handled)
            {
                CallGameClick(context);
            }
        }

        private void CallGameClick(EventContext context)
        {
            EventCallback1 orig = _origClickListener;
            if (orig == null)
            {
                return;
            }
            try
            {
                orig(context);
            }
            catch (Exception e)
            {
                WarnOnce("调用游戏原本的点击处理失败：" + e.Message);
            }
        }

        private bool TrySpectateFromClick(EventContext context)
        {
            if (!_watchFromList)
            {
                return false;
            }

            UIRoomList_Item_Button item = context == null ? null : context.data as UIRoomList_Item_Button;
            if (item == null)
            {
                return false;
            }

            UIRoomListPanel ui = _hookedUi;
            if (ui == null || ui.list_Room == null)
            {
                return false;
            }

            if (ui.list_Room.selectedIndex == -1)
            {
                return false;
            }

            long roomId = RoomIdOf(item);
            if (roomId == 0)
            {
                return false;
            }

            if (_spectatePending || Now() - _spectateAt < SpectateLockSeconds)
            {
                // 正在进观战，别叠加第二次
                return true;
            }

            RoomProbeState st = GetState(roomId);
            float now = Now();
            bool fresh = now - st.LastProbeAt < ProbeFreshSeconds;
            if (fresh && st.Started && !string.IsNullOrEmpty(st.WatchCode))
            {
                ClickAnim(item);
                PlaySpectate(st);
                return true;
            }

            if (fresh && st.Probed)
            {
                // 最近刚探明确实没开局：交回游戏原本的「加入房间」
                return false;
            }

            // 不知道开没开局：只探这一个房间，把这次点击先攒着，
            // 回包到了再决定是进观战（已开局）还是走官方加入（没开局）。
            _deferredAction = delegate
            {
                CallGameClick(context);
            };
            _deferredRoom = roomId;
            _deferredAt = now;

            if (now - st.LastProbeAt > ProbeRetrySeconds)
            {
                st.LastProbeAt = now;
                SendRefresh(roomId, st.ServerId, PendingList);
            }

            Emit("房间 " + roomId + " 是否开局未知，先探一次（约 0.1~2 秒）再决定");
            return true;
        }

        private void ClickAnim(UIRoomList_Item_Button item)
        {
            try
            {
                item.ClickScale.Play();
            }
            catch (Exception)
            {
            }
        }

        // 等待探测回包的点击：超时就按官方逻辑放行，别把点击吞掉
        private void TickDeferredClick(float now)
        {
            if (_deferredAction == null)
            {
                return;
            }
            if (now - _deferredAt < DeferredClickMaxAge)
            {
                return;
            }

            Emit("探测回包超时（房间 " + _deferredRoom + "），这次点击按游戏原本逻辑处理");
            ReleaseDeferred(true);
        }

        private void ReleaseDeferred(bool callGame)
        {
            System.Action action = _deferredAction;
            _deferredAction = null;
            _deferredRoom = 0;
            _deferredAt = -999f;

            if (callGame && action != null)
            {
                action();
            }
        }

        // =====================================================================
        // 进观战
        // =====================================================================

        private void PlaySpectate(RoomProbeState st)
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.watch == null || gm.account == null)
                {
                    Emit("进观战失败：游戏还没准备好");
                    return;
                }

                if (!gm.account.StartGameLicense())
                {
                    Emit("进观战失败：账号校验没过（StartGameLicense=false）");
                    return;
                }

                ClearProbes();
                _spectateAt = Now();
                _spectateEnterAt = Now();

                Emit("点「加入」→ 进观战：房间 " + st.RoomId + "，观战码 " + st.WatchCode
                    + "（第 " + st.Round + " 回合，" + st.Players + " 人）");

                RPCAsyncResult result = gm.watch.RequestWatchJoinRoomC2S(st.WatchCode);
                if (result == null)
                {
                    Emit("进观战失败：请求没能发出去");
                    return;
                }

                _spectatePending = true;
                long roomId = st.RoomId;
                result.OnFinished.AddOnce(delegate(RPCAsyncResult r)
                {
                    OnWatchJoinFinished(r, roomId);
                });
            }
            catch (Exception e)
            {
                Emit("进观战失败：" + e.Message);
            }
        }

        private void OnWatchJoinFinished(RPCAsyncResult result, long roomId)
        {
            try
            {
                int errId = result == null ? -1 : result.errId;
                if (errId != 0)
                {
                    _spectatePending = false;
                    Emit("观战请求被拒：err=" + errId + "（房间 " + roomId + "）");
                    ShowTip(11079);
                    return;
                }

                // 官方 watch join 一回包，客户端就已经在「房间进行中」里了，服务端紧接着就推 1002；
                // 这里立刻放行队列，等真的进了对局再收回（BattleStart 会自己置回 true）。
                SetPushRelease(true, "已加入观战房间");
                EmitVerbose("观战校验通过（房间 " + roomId + "），准备进对局");
                EnterWatchRoom(roomId);
            }
            catch (Exception e)
            {
                _spectatePending = false;
                Emit("处理观战回包失败：" + e.Message);
            }
        }

        private async void EnterWatchRoom(long roomId)
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null)
                {
                    _spectatePending = false;
                    return;
                }

                RoomInfo info = null;
                for (int i = 0; i < 50; i++)
                {
                    info = gm.room == null ? null : gm.room.curRoomInfo;
                    if (info != null && !info.IsSingleGameModel() && info.Id == roomId)
                    {
                        break;
                    }
                    await UniTask.Delay(100);
                }

                if (info == null || info.IsSingleGameModel() || info.Id != roomId)
                {
                    _spectatePending = false;
                    Emit("进观战失败：房间数据没准备好（room=" + roomId + "，当前=" + (info == null ? 0 : info.Id) + "）");
                    ShowTip(11079);
                    SendWatchExit("房间数据没准备好");
                    return;
                }

                if (info.WatchCount >= StaticGlobalData.ROOM_AUDIENCE_NUMBLIMIT)
                {
                    _spectatePending = false;
                    ShowTip(1008);
                    Emit("进观战失败：观众人数已满（" + info.WatchCount + "/" + StaticGlobalData.ROOM_AUDIENCE_NUMBLIMIT + "）");
                    SendWatchExit("观众人数已满");
                    return;
                }

                if (!gm.match.CheckOperateForMatch())
                {
                    _spectatePending = false;
                    gm.room.ClearRoomInfo();
                    SendWatchExit("账号当前不能观战");
                    return;
                }

                await SimpleSingletonProvider<UIManager>.inst.OpenPanel(UIPanelType.RoomHero);

                // 官方 WatchLogic.RequestWatchRefreshRoomStateC2S 是 async void：内部先 await PreLoadBattleAsset()
                // 再发包，预加载里任何一步抛异常，那个包就被静默吞掉了 —— 实测表现就是「请求发出去了，
                // 回包 20 秒没到」。所以这里自己直发，资源预加载统一放到 EnterBattleAsSpectator 里（await 的，
                // 出错能看见），时序也回到之前能拿到回包的时机。
                // 进观战的死结：官方 watch join 已经把我们放进「房间进行中」，服务端随后就开始推
                // 1002 预判行动；官方处理器 await ActionListener.WaitUntil(clientFinishReady)，
                // 而这个字段要等 BattleStart 跑完才为 true —— 回包排在推送后面，BattleStart 永远等不到，
                // 于是推送队列（25 条）和 5194 请求一起卡死。
                // 官方重连（RoomLogic.SyncRunningGame）就是这么破的：进对局前先自己控制这个开关。
                // 这里先把「本次对局资源已就绪」提前置真，让那条 await 立刻放行、队列排空；
                // 此时还不在 Battle 场景，动作会被 ActionListener 直接丢弃，不会去碰没建好的界面。
                SetPushRelease(true, "进观战");

                ClearProbes();
                _awaitSpectateRoomId = roomId;
                _awaitSpectateAt = Now();
                int serverId = info.info == null ? 0 : info.info.RoomServerId;
                EmitVerbose("已发出观战刷新请求（房间 " + roomId + "，server=" + serverId + "），回包由我们自己处理进对局");
                if (!SendRefresh(roomId, serverId, PendingNone))
                {
                    _awaitSpectateRoomId = 0;
                    _spectatePending = false;
                    SetPushRelease(false, "观战刷新发送失败");
                    Emit("观战刷新请求发送失败（房间 " + roomId + "）");
                    ShowTip(11079);
                    return;
                }
                _spectatePending = false;
            }
            catch (Exception e)
            {
                _spectatePending = false;
                Emit("进观战失败：" + e.Message);
                SendWatchExit("进观战异常");
            }
        }

        /// <summary>
        /// 提前放行 / 收回 ActionListener 那条 await clientFinishReady 的推送队列。
        /// 官方重连（RoomLogic.SyncRunningGame）就是这么自己开关这个字段的；我们只在
        /// 「已发观战刷新、等回包」这段窗口里临时放行，失败或超时一定要收回，
        /// 否则大厅里收到推送会被当成「对局中」直接处理。
        /// </summary>
        private void SetPushRelease(bool value, string why)
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.battle == null)
                {
                    return;
                }
                if (gm.battle.clientFinishReady == value)
                {
                    return;
                }
                gm.battle.clientFinishReady = value;
                EmitVerbose((value ? "已提前放行推送队列" : "已收回推送放行") + "（" + why + "）");
            }
            catch (Exception e)
            {
                WarnOnce("切换推送放行失败：" + e.Message);
            }
        }

        private void ShowTip(int code)
        {
            try
            {
                SimpleSingletonProvider<UIManager>.inst.systemTips.ShowTips(code.GetLocal(UIStringType.Spectate));
            }
            catch (Exception)
            {
            }
        }

        // =====================================================================
        // 探测：发 WatchRefreshRoomStateC2S，回包里读房间是否已开局 + 观战码
        // =====================================================================

        private bool SendRefresh(long roomId, int serverId, int kind)
        {
            try
            {
                NetManager net = MonoSingletonProvider<NetManager>.inst;
                if (net == null || net.RPC == null || net.RPC.WatchRefreshRoomStateC2S == null)
                {
                    return false;
                }

                _pendingKind = kind;
                _pendingRoom = roomId;
                _pendingServer = serverId;
                _pendingAt = Now();
                if (kind == PendingList)
                {
                    _awaiting[roomId] = _pendingAt;
                }

                net.RPC.WatchRefreshRoomStateC2S.WatchRefreshRoomStateC2SCall(new WatchRefreshRoomStateC2S
                {
                    RoomId = roomId,
                    RoomServerId = serverId
                });
                return true;
            }
            catch (Exception e)
            {
                ClearPending();
                WarnOnce("发送观战刷新失败：" + e.Message);
                return false;
            }
        }

        private void ClearPending()
        {
            _pendingKind = PendingNone;
            _pendingRoom = 0;
            _pendingServer = 0;
        }

        private void ClearProbes()
        {
            if (_pendingKind == PendingList)
            {
                ClearPending();
            }
        }

        private void ExpireAwaiting(float now)
        {
            if (_awaiting.Count == 0)
            {
                return;
            }

            List<long> expired = null;
            foreach (KeyValuePair<long, float> pair in _awaiting)
            {
                if (now - pair.Value > AwaitingExpireSeconds)
                {
                    if (expired == null)
                    {
                        expired = new List<long>();
                    }
                    expired.Add(pair.Key);
                }
            }

            if (expired == null)
            {
                return;
            }
            for (int i = 0; i < expired.Count; i++)
            {
                _awaiting.Remove(expired[i]);
            }
        }

        private RoomProbeState GetState(long roomId)
        {
            RoomProbeState st;
            if (!_rooms.TryGetValue(roomId, out st))
            {
                st = new RoomProbeState();
                st.RoomId = roomId;
                st.LastProbeAt = -999f;
                _rooms[roomId] = st;
            }
            return st;
        }

        // ---------------- 回包 ----------------

        private async UniTask OnRefreshS2C(
            WatchRefreshRoomStateS2C model,
            int errId,
            bool isDispatch,
            WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate inner)
        {
            bool ours = false;

            try
            {
                long respRoom = (model == null || model.Room == null) ? 0 : model.Room.Id;
                ours = IsProbeResponse(respRoom);
                if (ours)
                {
                    HandleProbeResponse(model, errId, respRoom);
                }
            }
            catch (Exception e)
            {
                ours = true;
                WarnOnce("解析观战刷新回包失败：" + e.Message);
            }

            if (!ours && _awaitSpectateRoomId != 0 && Now() - _awaitSpectateAt < 20f)
            {
                long want = _awaitSpectateRoomId;
                _awaitSpectateRoomId = 0;
                await EnterBattleAsSpectator(model, errId, want);
                await UniTask.CompletedTask;
                return;
            }

            if (!ours && inner != null)
            {
                try
                {
                    await inner(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发观战刷新回包失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }

        /// <summary>
        /// 自己进观战对局：照抄 WatchLogic.OnWatchRefreshRoomStateS2CServerCallBack 的三步，
        /// 但跳过 SteamMatchmaking.JoinLobbyAsync（我们是观众，不在那个 Steam 大厅里，
        /// 那一步在观战时抛 NullReferenceException，官方处理器就断在那里、后面的 BattleStart 永远不执行）。
        /// </summary>
        private async UniTask EnterBattleAsSpectator(WatchRefreshRoomStateS2C model, int errId, long wantRoom)
        {
            try
            {
                if (errId != 0)
                {
                    Emit("观战刷新回包错误码 " + errId + "（房间 " + wantRoom + "），不进对局");
                    return;
                }
                if (model == null || model.Room == null)
                {
                    Emit("观战刷新回包没有房间数据（房间 " + wantRoom + "），不进对局");
                    return;
                }

                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                EmitVerbose("收到观战房间数据：房间 " + model.Room.Id + "，玩家 " + model.Room.Players.Count + " 人，开始进对局");

                // 和官方重连一致：加载期间先关掉，之后到达的推送就排队等 BattleStart 结束再处理，
                // 不会在场景还没建好的时候跑动作逻辑；BattleStart 结束时官方会自己置回 true。
                SetPushRelease(false, "开始加载对局");

                try
                {
                    gm.lockExpressionPlayerID.Clear();
                }
                catch (Exception e)
                {
                    WarnOnce("清空锁定的表情列表失败：" + e.Message);
                }

                // 照官方 OnWatchJoinRoomS2CServerCallBack 做的事情补齐观战者状态：
                // Hero.Affirm、SubscribePlayerId、IsFollow —— GetSelfPlayerData() 靠 SubscribePlayerId
                // 找「自己」，这三样缺一样，后面的战斗界面就会拿到 null 然后炸。
                EmulateWatchJoinState(gm, model.Room);

                try
                {
                    gm.room.roomController.SwitchRoomState(model.Room, RoomStateType.RUNNING);
                    EmitVerbose("已切换到对局状态，开始加载场景");
                }
                catch (Exception e)
                {
                    WarnOnce("切换对局状态失败：" + e);
                    return;
                }

                // SwitchRoomState 会把 localRoom 换成回包里的 Room，观战者名单也一并换掉；
                // 服务端没把我们列进去时自己补上，否则 IsWatcher(自己)=false，GetSelfPlayerData 又变 null。
                EnsureWatcherListed(gm);

                // 官方 BattleStart 跑在 await SteamMatchmaking.JoinLobbyAsync(...) 之后，也就是一个新的续体栈上；
                // 我们这边原本是同步跑在 socket 收包 → RPC 派发这层已经很深的栈里，BattleStart 的重活
                // （ActivateScene、逐个 InitCharacter、ReadyBattleUI 建面板）直接把栈压穿 —— 崩溃签名正是
                // 0xC00000FD (EXCEPTION_STACK_OVERFLOW)。所以下面必须真正让出一次（await 到新栈段）再启动对局。
                try
                {
                    await SimpleSingletonProvider<Core.InternalAssetManager>.inst.PreLoadBattleAsset();
                }
                catch (Exception e)
                {
                    WarnOnce("启动对局前预加载资源失败：" + e.Message);
                }

                EmitVerbose("让出一帧后再启动对局（避免在回包栈上跑 BattleStart）");
                await UniTask.DelayFrame(1);
                await UniTask.Yield();

                EmitVerbose("开始 BattleStart（房间 " + model.Room.Id + "）");
                await gm.battle.BattleStart(initialization: false);
                Emit("观战已进入对局：房间 " + model.Room.Id);

                WatchEnteredDiagnostics(model.Room.Id);
            }
            catch (Exception e)
            {
                WarnOnce("进观战失败：" + e);
            }
            await UniTask.CompletedTask;
        }

        /// <summary>
        /// 照官方观战加入（WatchLogic.OnWatchJoinRoomS2CServerCallBack）补齐观战者状态：
        /// 每个玩家的 Hero.Affirm、SubscribePlayerId（跟随看谁）、IsFollow。
        /// GetSelfPlayerData() 是靠 SubscribePlayerId 找「自己」的，缺了它战斗界面会拿到 null。
        /// </summary>
        private void EmulateWatchJoinState(GameLogicManager gm, Room room)
        {
            long selfId = 0;
            try
            {
                selfId = gm.account.GetPlayerID();
            }
            catch (Exception)
            {
            }

            int affirmed = 0;
            long firstPlayerId = 0;
            try
            {
                foreach (Player p in room.Players)
                {
                    if (p == null)
                    {
                        continue;
                    }
                    if (firstPlayerId == 0)
                    {
                        firstPlayerId = p.Id;
                    }
                    if (p.Hero != null && !p.Hero.Affirm)
                    {
                        p.Hero.Affirm = true;
                        affirmed++;
                    }
                }
            }
            catch (Exception e)
            {
                WarnOnce("设置玩家确认状态失败：" + e.Message);
            }

            long sub = 0;
            try
            {
                sub = gm.watch.SubscribePlayerId.Value;
            }
            catch (Exception)
            {
            }

            bool subValid = false;
            foreach (Player p in room.Players)
            {
                if (p != null && p.Id == sub)
                {
                    subValid = true;
                    break;
                }
            }

            if (!subValid)
            {
                long desired = firstPlayerId != 0 ? firstPlayerId : sub;
                try
                {
                    // 官方 WatchLogic.OnWatchJoinRoomS2CServerCallBack(:116) 用的是 JustSetValue：
                    // 只写值不派发监听，避免在 BattleStart 之前把 UI 回调勾起来碰到还没建好的界面。
                    gm.watch.SubscribePlayerId.JustSetValue(desired);
                    EmitVerbose("观战跟随目标设为 " + desired + "（原来是 " + sub + "，不在本局玩家列表里）");
                    sub = desired;
                }
                catch (Exception e)
                {
                    WarnOnce("设置观战跟随目标失败：" + e.Message);
                }
            }

            try
            {
                gm.watch.IsFollow.JustSetValue(true);
            }
            catch (Exception e)
            {
                WarnOnce("设置关注开关失败：" + e.Message);
            }

            EmitVerbose("已补齐观战者状态：确认 " + affirmed + " 人，跟随目标=" + sub + "，自己=" + selfId);
        }

        /// <summary>
        /// 确保观战者名单里有自己：IsWatcher(自己) 为真，GetSelfPlayerData 才会走 SubscribePlayerId 那条路。
        /// </summary>
        private void EnsureWatcherListed(GameLogicManager gm)
        {
            try
            {
                long selfId = gm.account.GetPlayerID();
                if (selfId == 0)
                {
                    return;
                }
                RoomInfo local = (gm.room == null || gm.room.roomController == null) ? null : gm.room.roomController.localRoom;
                if (local == null)
                {
                    EmitVerbose("观战者名单检查跳过：本地房间还不存在");
                    return;
                }
                var list = local.WatchPlayers;
                if (list == null)
                {
                    EmitVerbose("观战者名单为空（服务端没给），跳过");
                    return;
                }
                foreach (Player p in list)
                {
                    if (p != null && p.Id == selfId)
                    {
                        EmitVerbose("观战者名单里已有自己，IsWatcher=" + gm.watch.IsWatcher(selfId));
                        return;
                    }
                }
                list.Add(new Player { Id = selfId });
                EmitVerbose("观战者名单里没有自己，已补上（" + selfId + "），IsWatcher=" + gm.watch.IsWatcher(selfId));
            }
            catch (Exception e)
            {
                WarnOnce("检查观战者名单失败：" + e.Message);
            }
        }

        /// <summary>
        /// 进对局后只在 1 秒、5 秒各打一条进度，之后仅当出现异常（取不到自己 / 单位数变化 / 不在 RUNNING）时才补一条。
        /// 换房间或退出时上一轮监控会静默结束，避免两个房间的监控同时往日志里写。
        /// </summary>
        private async void WatchEnteredDiagnostics(long roomId)
        {
            int gen = ++_diagGen;
            string lastState = null;
            int lastPlayers = -1;
            bool lastSelfOk = true;

            for (int i = 1; i <= 20; i++)
            {
                try
                {
                    await UniTask.Delay(500);
                }
                catch (Exception)
                {
                    return;
                }

                if (gen != _diagGen)
                {
                    // 已经换房间/退出观战，这一轮不再输出
                    return;
                }

                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.battle == null)
                {
                    Emit("进对局监控结束：游戏状态没了（房间 " + roomId + "）");
                    return;
                }

                BattlePlayerData self = null;
                try
                {
                    self = gm.battle.GetSelfPlayerData();
                }
                catch (Exception)
                {
                }

                int players = 0;
                try
                {
                    players = gm.battle.PlayerDatas.Count;
                }
                catch (Exception)
                {
                }

                string state = "";
                try
                {
                    state = gm.room.roomController.roomStateType.ToString();
                }
                catch (Exception)
                {
                }

                bool selfOk = self != null;
                bool abnormal = !selfOk || players == 0 || state != "RUNNING";
                bool checkpoint = (i == 2 || i == 10);
                bool changed = (selfOk != lastSelfOk || players != lastPlayers || state != lastState);

                if (checkpoint || (abnormal && changed))
                {
                    Emit((abnormal ? "进对局监控（异常）" : "进对局监控") + " " + (i / 2f).ToString("0.#") + "s：房间 " + roomId
                        + " 状态=" + state + " 单位=" + players
                        + " 自己=" + (selfOk ? ("有(" + self.player.Id + ")") : "null"));
                }

                lastState = state;
                lastPlayers = players;
                lastSelfOk = selfOk;
            }
        }

        private bool IsProbeResponse(long respRoom)
        {
            if (_pendingKind != PendingNone)
            {
                return true;
            }
            if (respRoom != 0 && _awaiting.ContainsKey(respRoom))
            {
                return true;
            }
            if (respRoom == 0 && _awaiting.Count > 0)
            {
                return true;
            }
            return false;
        }

        private void HandleProbeResponse(WatchRefreshRoomStateS2C model, int errId, long respRoom)
        {
            int kind = _pendingKind;
            long attributed = respRoom;

            if (attributed == 0)
            {
                attributed = kind != PendingNone ? _pendingRoom : 0;
            }

            long pendingRoom = _pendingRoom;
            ClearPending();

            if (respRoom != 0)
            {
                _awaiting.Remove(respRoom);
            }
            if (attributed != 0)
            {
                _awaiting.Remove(attributed);
            }
            if (pendingRoom != 0)
            {
                _awaiting.Remove(pendingRoom);
            }

            if (kind == PendingFriend)
            {
                ReportFriend(model, errId, pendingRoom);
                return;
            }

            if (attributed == 0)
            {
                Emit("收到无法归因的观战刷新回包 err=" + errId);
                return;
            }

            ApplyRoomProbe(attributed, model, errId);
        }

        private void ApplyRoomProbe(long roomId, WatchRefreshRoomStateS2C model, int errId)
        {
            RoomProbeState st = GetState(roomId);
            Room room = model == null ? null : model.Room;

            string code = room == null ? "" : (room.WatchCode ?? "");
            bool running = room != null && room.State == Room.Types.State.Running && !string.IsNullOrEmpty(code);

            bool wasStarted = st.Started;
            string oldCode = st.WatchCode ?? "";

            st.LastProbeAt = Now();
            st.Started = errId == 0 && running;
            st.WatchCode = code;
            if (room != null)
            {
                st.Round = room.Round;
                st.Players = room.Players == null ? 0 : room.Players.Count;
                st.ServerId = room.RoomServerId != 0 ? room.RoomServerId : st.ServerId;
            }

            if (st.Started)
            {
                if (!wasStarted || oldCode != code)
                {
                    Emit("房间 " + roomId + " 已开局：第 " + st.Round + " 回合，" + st.Players + " 人，观战码=" + code);
                }
            }
            else if (wasStarted)
            {
                Emit("房间 " + roomId + " 现在不是开局状态（err=" + errId + "，state=" + (room == null ? "null" : room.State.ToString()) + "）");
            }

            st.Probed = true;

            // 有攒着的点击且就是这个房间：现在能决定了
            if (_deferredAction == null || _deferredRoom != roomId)
            {
                return;
            }

            if (st.Started && !string.IsNullOrEmpty(st.WatchCode))
            {
                _deferredAction = null;
                _deferredRoom = 0;
                _deferredAt = -999f;
                ClickAnimByRoom(roomId);
                PlaySpectate(st);
            }
            else
            {
                ReleaseDeferred(true);
            }
        }

        // 回包到达时手上只有房间号，重新从列表里找到那一行播点击动画
        private void ClickAnimByRoom(long roomId)
        {
            try
            {
                UIRoomListPanel ui = _hookedUi;
                if (ui == null || ui.list_Room == null)
                {
                    return;
                }
                int count = ui.list_Room.numChildren;
                for (int i = 0; i < count; i++)
                {
                    UIRoomList_Item_Button item = ui.list_Room.GetChildAt(i) as UIRoomList_Item_Button;
                    if (item != null && RoomIdOf(item) == roomId)
                    {
                        ClickAnim(item);
                        return;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        // =====================================================================
        // 好友探针（旧调试功能，默认关闭）
        // =====================================================================

        private void ProbeFriendRoom()
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.friend == null)
                {
                    return;
                }

                FriendData target = PickTarget(gm.friend);
                if (target == null)
                {
                    if (Now() >= _nextNoFriendLogAt)
                    {
                        _nextNoFriendLogAt = Now() + 15f;
                        Emit("好友列表里暂时没有还在对局中的好友（先在游戏里打开好友列表刷新一下）");
                    }
                    return;
                }

                long roomId = target.roomInfo.roomId;
                int serverId = target.roomInfo.roomServerId;
                Emit("探好友房间：" + target.Nick + "(" + target.playerId + ") room=" + roomId + " server=" + serverId);
                SendRefresh(roomId, serverId, PendingFriend);
            }
            catch (Exception e)
            {
                Emit("好友探测失败：" + e.Message);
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

        private void ReportFriend(WatchRefreshRoomStateS2C model, int errId, long roomId)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("回包 WatchRefreshRoomStateS2C err=").Append(errId);
            sb.Append(" 请求room=").Append(roomId);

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
            sb.Append(" round=").Append(room.Round);
            sb.Append(" players=").Append(room.Players == null ? 0 : room.Players.Count);
            sb.Append(" watchCode=[").Append(room.WatchCode).Append("]");
            Emit(sb.ToString());

            if (errId == 0 && !string.IsNullOrEmpty(room.WatchCode))
            {
                if (!_found)
                {
                    _found = true;
                    _foundCode = room.WatchCode;
                    WriteFile("watchcode-" + room.Id + ".txt", room.WatchCode);
                }
            }

            ApplyRoomProbe(room.Id, model, errId);
        }

        private void LogInRoomCode()
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null || gm.room == null)
                {
                    return;
                }

                RoomInfo info = gm.room.curRoomInfo;
                string code = info == null ? null : info.watchCode;
                if (string.IsNullOrEmpty(code) || code == _lastInRoomCode)
                {
                    return;
                }

                _lastInRoomCode = code;
                Emit("本机所在房间观战码=" + code + "（room=" + info.Id + "）");
            }
            catch (Exception)
            {
            }
        }

        // =====================================================================
        // 回包钩子安装
        // =====================================================================

        private static bool IsHookPresent(Delegate current, Delegate installed, ref Delegate lastSeen)
        {
            if (installed == null)
            {
                return false;
            }
            if (ReferenceEquals(current, installed) || (lastSeen != null && ReferenceEquals(current, lastSeen)))
            {
                return true;
            }
            if (current != null && DelegateContains(current, installed))
            {
                lastSeen = current;
                return true;
            }
            return false;
        }

        private static bool DelegateContains(Delegate root, Delegate sought)
        {
            if (root == null || sought == null)
            {
                return false;
            }
            List<object> visited = new List<object>(8);
            return DelegateContainsCore(root, sought, 0, visited);
        }

        private static bool DelegateContainsCore(Delegate current, Delegate sought, int depth, List<object> visited)
        {
            if (current == null)
            {
                return false;
            }
            if (ReferenceEquals(current, sought) || current.Equals(sought))
            {
                return true;
            }
            if (depth >= 8 || VisitedContains(visited, current))
            {
                return false;
            }
            visited.Add(current);

            try
            {
                Delegate[] list = current.GetInvocationList();
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++)
                    {
                        Delegate item = list[i];
                        if (item == null)
                        {
                            continue;
                        }
                        if (ReferenceEquals(item, sought) || item.Equals(sought))
                        {
                            return true;
                        }
                        object target = item.Target;
                        if (target == null || VisitedContains(visited, target))
                        {
                            continue;
                        }
                        visited.Add(target);

                        for (Type t = target.GetType(); t != null && t != typeof(object); t = t.BaseType)
                        {
                            FieldInfo[] fields = t.GetFields(
                                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                            for (int j = 0; j < fields.Length; j++)
                            {
                                FieldInfo field = fields[j];
                                if (!typeof(Delegate).IsAssignableFrom(field.FieldType)
                                    && field.FieldType != typeof(object))
                                {
                                    continue;
                                }
                                object value = field.GetValue(target);
                                if (value is Delegate nested && DelegateContainsCore(nested, sought, depth + 1, visited))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return false;
        }

        private static bool VisitedContains(List<object> visited, object obj)
        {
            for (int i = 0; i < visited.Count; i++)
            {
                if (ReferenceEquals(visited[i], obj))
                {
                    return true;
                }
            }
            return false;
        }

        private void TryInstall()
        {
            try
            {
                NetManager net = MonoSingletonProvider<NetManager>.inst;
                if (net == null || net.RPC == null)
                {
                    return;
                }

                WatchRefreshRoomStateS2CRPC refresh = net.RPC.WatchRefreshRoomStateS2C;
                if (refresh != null && !IsHookPresent(refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync, _ourRefresh, ref _lastSeenRefresh))
                {
                    WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate prev = refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync;
                    WatchRefreshRoomStateS2CRPC.OnWatchRefreshRoomStateS2CServerDelegate wrapped =
                        (model, errId, isDispatch) => OnRefreshS2C(model, errId, isDispatch, prev);
                    _refreshRpc = refresh;
                    _prevRefresh = prev;
                    _ourRefresh = wrapped;
                    _lastSeenRefresh = wrapped;
                    refresh.OnWatchRefreshRoomStateS2CServerCallBackAsync = wrapped;
                }

                WatchJoinRoomS2CRPC join = net.RPC.WatchJoinRoomS2C;
                if (join != null && !IsHookPresent(join.OnWatchJoinRoomS2CServerCallBackAsync, _ourJoin, ref _lastSeenJoin))
                {
                    WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate prev = join.OnWatchJoinRoomS2CServerCallBackAsync;
                    WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate wrapped =
                        (model, errId, isDispatch) => OnJoinS2C(model, errId, isDispatch, prev);
                    _joinRpc = join;
                    _prevJoin = prev;
                    _ourJoin = wrapped;
                    _lastSeenJoin = wrapped;
                    join.OnWatchJoinRoomS2CServerCallBackAsync = wrapped;
                }

                WatchExitRoomS2CRPC exit = net.RPC.WatchExitRoomS2C;
                if (exit != null && !IsHookPresent(exit.OnWatchExitRoomS2CServerCallBackAsync, _ourExit, ref _lastSeenExit))
                {
                    WatchExitRoomS2CRPC.OnWatchExitRoomS2CServerDelegate prev = exit.OnWatchExitRoomS2CServerCallBackAsync;
                    WatchExitRoomS2CRPC.OnWatchExitRoomS2CServerDelegate wrapped =
                        (model, errId, isDispatch) => OnExitS2C(model, errId, isDispatch, prev);
                    _exitRpc = exit;
                    _prevExit = prev;
                    _ourExit = wrapped;
                    _lastSeenExit = wrapped;
                    exit.OnWatchExitRoomS2CServerCallBackAsync = wrapped;
                }

                RoundStartS2CRPC roundStart = net.RPC.RoundStartS2C;
                if (roundStart != null && !IsHookPresent(roundStart.OnRoundStartS2CServerCallBackAsync, _ourRoundStart, ref _lastSeenRoundStart))
                {
                    RoundStartS2CRPC.OnRoundStartS2CServerDelegate prev = roundStart.OnRoundStartS2CServerCallBackAsync;
                    RoundStartS2CRPC.OnRoundStartS2CServerDelegate wrapped =
                        (model, errId, isDispatch) => OnRoundStartS2C(model, errId, isDispatch, prev);
                    _roundStartRpc = roundStart;
                    _prevRoundStart = prev;
                    _ourRoundStart = wrapped;
                    _lastSeenRoundStart = wrapped;
                    roundStart.OnRoundStartS2CServerCallBackAsync = wrapped;
                }

            }
            catch (Exception e)
            {
                WarnOnce("安装回包钩子失败：" + e.Message);
            }
        }

        private async UniTask OnJoinS2C(
            WatchJoinRoomS2C model,
            int errId,
            bool isDispatch,
            WatchJoinRoomS2CRPC.OnWatchJoinRoomS2CServerDelegate inner)
        {
            try
            {
                if (model != null && errId != 0)
                {
                    EmitVerbose("WatchJoinRoomS2C err=" + errId + " room=" + model.RoomId);
                }
            }
            catch (Exception)
            {
            }

            if (inner != null)
            {
                try
                {
                    await inner(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发观战加入回包失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }

        // =====================================================================
        // 退出观战（进观战失败时退订，避免服务端一直往这里灌对局推送）
        // =====================================================================

        private void SendWatchExit(string why)
        {
            try
            {
                NetManager net = MonoSingletonProvider<NetManager>.inst;
                if (net == null || net.RPC == null || net.RPC.WatchExitRoomC2S == null)
                {
                    return;
                }
                _lastExitAt = Now();
                net.RPC.WatchExitRoomC2S.WatchExitRoomC2SCall(new WatchExitRoomC2S());
                EmitVerbose("已退订观战推送（" + why + "）");
            }
            catch (Exception e)
            {
                WarnOnce("退订观战推送失败：" + e.Message);
            }
        }

        private async UniTask OnExitS2C(
            WatchExitRoomS2C model,
            int errId,
            bool isDispatch,
            WatchExitRoomS2CRPC.OnWatchExitRoomS2CServerDelegate inner)
        {
            // 自己发的退出（isDispatch=false）别让官方处理器接手：
            // 官方那条分支会把房间信息清掉并结束对局界面。
            bool mine = !isDispatch && Now() - _lastExitAt < 30f;
            if (mine)
            {
                EmitVerbose("观战退订回包 err=" + errId);
                await UniTask.CompletedTask;
                return;
            }

            if (inner != null)
            {
                try
                {
                    await inner(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发观战退出回包失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }

        // =====================================================================
        // 推送安全网：不在对局里时收到 RoundStartS2C，官方会永久等待，直接把推送队列卡死
        // =====================================================================

        private static bool InRoomOrBattle()
        {
            try
            {
                GameLogicManager gm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (gm == null)
                {
                    return false;
                }
                if (gm.battle != null && gm.battle.clientFinishReady)
                {
                    return true;
                }
                RoomInfo info = gm.room == null ? null : gm.room.curRoomInfo;
                if (info == null)
                {
                    return false;
                }
                if (info.Id != 0)
                {
                    return true;
                }
                return info.IsSingleGameModel();
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>当前是否真的在战斗场景里（进观战前，场景还是大厅）。</summary>
        private static bool InBattleSceneNow()
        {
            try
            {
                return SimpleSingletonProvider<SceneManager>.inst.currentType.Value == SceneType.Battle;
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>是否正处在「点了加入 → 还没进到对局场景」这段窗口里。</summary>
        private bool SpectateEntering()
        {
            return _spectateEnterAt > 0f && Now() - _spectateEnterAt < SpectateEnterWindowSeconds;
        }

        private async UniTask OnRoundStartS2C(
            RoundStartS2C model,
            int errId,
            bool isDispatch,
            RoundStartS2CRPC.OnRoundStartS2CServerDelegate inner)
        {
            if (!InRoomOrBattle() || (SpectateEntering() && !InBattleSceneNow()))
            {
                // 不在房间里，官方那条 await WaitUntil(clientFinishReady) 永远不会满足，
                // 推送队列就再也出不了队（游戏看起来像卡死）。这里直接丢掉。
                _droppedRoundStarts++;
                if (Now() >= _nextRoundStartWarnAt)
                {
                    _nextRoundStartWarnAt = Now() + 10f;
                    Emit("丢弃了不在对局时收到的回合开始推送（累计 " + _droppedRoundStarts
                        + " 条），否则会把推送队列卡死");
                }
                await UniTask.CompletedTask;
                return;
            }

            if (inner != null)
            {
                try
                {
                    await inner(model, errId, isDispatch);
                }
                catch (Exception e)
                {
                    WarnOnce("转发回合开始推送失败：" + e.Message);
                }
            }

            await UniTask.CompletedTask;
        }


        // =====================================================================
        // 配置 / 输出
        // =====================================================================

        private void ReadConfig()
        {
            ModConfig cfg = Config;
            if (cfg == null)
            {
                return;
            }

            bool changed = cfg.SetDefault(KeyWatchFromList, true, ConfigDoc.Of(
                "开着的时候，房间列表里已经开局的房间点「加入」直接进观战，不再尝试加入。",
                "開著的時候，房間列表裡已經開局的房間點「加入」直接進觀戰。",
                "When on, joining an already-started room in the room list spectates it instead.",
                "オンのとき、開始済みの部屋を「参加」すると観戦に入る。"));
            changed |= cfg.SetDefault(KeyFriend, "", ConfigDoc.Of(
                "调试用：要探测的好友 SteamID，留空 = 自动挑第一个还在对局中的好友（需要同时打开 autoProbe）。",
                "除錯用：要探測的好友 SteamID，留空 = 自動挑第一個還在對局中的好友（需要同時打開 autoProbe）。",
                "Debug: SteamID of the friend room to probe. Empty = first friend in a match.",
                "デバッグ用：調べるフレンドの SteamID。空 = 対戦中のフレンドを自動で選ぶ。"));
            changed |= cfg.SetDefault(KeyInterval, 6, ConfigDoc.Of(
                "调试用：好友探测的间隔秒数。",
                "除錯用：好友探測的間隔秒數。",
                "Debug: seconds between friend probes.",
                "デバッグ：フレンドプローブの間隔（秒）。"));
            changed |= cfg.SetDefault(KeyAuto, false, ConfigDoc.Of(
                "调试用：是否自动探测好友所在房间（正常玩不用打开）。",
                "除錯用：是否自動探測好友所在房間（正常玩不用打開）。",
                "Debug: automatically probe the friend's room (not needed for normal use).",
                "デバッグ：フレンドの部屋を自動で調べる（通常は不要）。"));
            changed |= cfg.SetDefault(KeyRoomCode, false, ConfigDoc.Of(
                "调试用：是否记录本机所在房间的观战码。",
                "除錯用：是否記錄本機所在房間的觀戰碼。",
                "Debug: also log the watch code of your own room.",
                "デバッグ：自分の部屋の観戦コードも記録する。"));
            changed |= cfg.SetDefault(KeyVerbose, false, ConfigDoc.Of(
                "详细日志：打开后会把进对局的每一步（预加载、切换状态、BattleStart 等）都写进日志，排查问题时用，正常玩游戏不用打开。",
                "詳細日誌：打開後會把進對局的每一步都寫進日誌，排查問題時用，正常玩遊戲不用打開。",
                "Verbose logging: writes every spectate step to the log. Only needed when troubleshooting.",
                "詳細ログ：観戦の各手順をログに書く（調査用）。通常はオフ。"));

            if (changed)
            {
                cfg.SaveIfDirty();
            }

            _watchFromList = cfg.GetBool(KeyWatchFromList, true);

            _targetFriendId = cfg.GetString(KeyFriend, "");
            if (_targetFriendId == null)
            {
                _targetFriendId = "";
            }
            _targetFriendId = _targetFriendId.Trim();

            _probeInterval = cfg.GetFloat(KeyInterval, 6f);
            if (_probeInterval < 2f) _probeInterval = 2f;
            if (_probeInterval > 120f) _probeInterval = 120f;

            _autoProbe = cfg.GetBool(KeyAuto, false);
            _logInRoomCode = cfg.GetBool(KeyRoomCode, false);
            _verbose = cfg.GetBool(KeyVerbose, false);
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
                try { Log.Warn("建立输出目录失败：" + e.Message); } catch (Exception) { }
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

            if (_outDir == null)
            {
                return;
            }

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

        /// <summary>细节日志：默认不打，verboseLog 打开后才打，避免把玩家日志刷满。</summary>
        private void EmitVerbose(string line)
        {
            if (_verbose)
            {
                Emit(line);
            }
        }

        private void WriteFile(string name, string text)
        {
            if (_outDir == null)
            {
                return;
            }
            try
            {
                File.WriteAllText(Path.Combine(_outDir, name), text, new UTF8Encoding(false));
            }
            catch (Exception)
            {
            }
        }

        private void WarnOnce(string message)
        {
            if (_warnCount++ > 8)
            {
                return;
            }
            try
            {
                Log.Warn(message);
            }
            catch (Exception)
            {
            }
        }

        private static FieldInfo FindField(Type type, string name)
        {
            try
            {
                return type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class RoomProbeState
        {
            public long RoomId;
            public int ServerId;
            public int Round;
            public int Players;
            public bool Started;
            public bool Probed;
            public string WatchCode = "";
            public float LastProbeAt = -999f;
        }
    }
}
