using CesiumLoader.SDK.Manifests;

[assembly: ModManifest(
    "观战助手",
    "2.9.3",
    "TenkinMori",
    "已经开局的房间，点「加入」直接进观战（房间列表和好友列表都行），进对局不会卡住。",
    Permissions = ModPermission.ReadGameState | ModPermission.ModifyGameState | ModPermission.Network | ModPermission.InterceptOutgoingRpc,
    SdkVersion = "3.1.1")]
