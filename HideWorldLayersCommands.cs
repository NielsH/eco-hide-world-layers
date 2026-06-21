namespace Eco.Mods.HideWorldLayers
{
    using Eco.Gameplay.Systems.Chat;
    using Eco.Gameplay.Systems.Messaging.Chat.Commands;
    using Eco.Shared.Localization;

    [ChatCommandHandler]
    public static class HideWorldLayersCommands
    {
        [ChatCommand("Controls the Hide World Layers mod.", ChatAuthorizationLevel.Admin)]
        public static void Layers() { }

        [ChatSubCommand("Layers", "Hides all map overlays (world layers, property, settlement influence, markers) for everyone.", ChatAuthorizationLevel.Admin)]
        public static void Hide(IChatClient client)
        {
            var changed = HideWorldLayersPlugin.Obj.Hide();
            client.Msg(changed ? Localizer.DoStr("Map overlays are now hidden for everyone.")
                               : Localizer.DoStr("Map overlays are already hidden."));
        }

        [ChatSubCommand("Layers", "Shows all map overlays for everyone. They are hidden again automatically on server restart.", ChatAuthorizationLevel.Admin)]
        public static void Show(IChatClient client)
        {
            var changed = HideWorldLayersPlugin.Obj.Show();
            client.Msg(changed ? Localizer.DoStr("Map overlays are now visible for everyone. They will be hidden again on the next server restart.")
                               : Localizer.DoStr("Map overlays are already visible."));
        }
    }
}
