using CesiumLoader.SDK.Manifests;

[assembly: ModManifest(
    "观战码探针",
    "1.0.0",
    "TenkinMori",
    "试验用探针：对好友所在房间发观战刷新，把回包里的观战码记到 mods/WatchProbe/out。",
    Permissions = ModPermission.ReadGameState | ModPermission.ModifyGameState | ModPermission.Network | ModPermission.InterceptOutgoingRpc,
    SdkVersion = "3.1.1")]
