using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace FishMemories;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/fishies";
    [PluginService] internal static IDalamudPluginInterface Interface { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IGameGui Gui { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;
    [PluginService] internal static IClientState Client { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;

    [PluginService] internal static IDataManager GameData { get; private set; } = null!;

    private readonly WindowSystem windows = new("FishMemoriesSharingPreview");
    private readonly PlaqueWindow plaque;
    private readonly bool ownsCommand;

    public Plugin()
    {
        var config = Path.Combine(Interface.GetPluginConfigDirectory(), "preview-only");
        plaque = new PlaqueWindow(new AquariumCatalog(config), Log,
            path => new AquariumPlacement(path, Gui, Objects, Client, Conditions, Log));
        windows.AddWindow(plaque);
        ownsCommand = Commands.AddHandler(Command, new CommandInfo((_, _) => Open())
            { HelpMessage = "Open Fish Memories and manage your aquarium plaques." });
        if (!ownsCommand)
            Log.Warning($"{Command} is already in use. Open this plugin from the Dalamud plugin list instead.");
        Interface.UiBuilder.Draw += Draw;
        Interface.UiBuilder.OpenMainUi += Open;
        Interface.UiBuilder.OpenConfigUi += Open;
    }

    private void Draw()
    {
        windows.Draw();
        plaque.DrawOverlays(Objects, Client, Conditions);
    }

    private void Open() => plaque.IsOpen = true;

    public void Dispose()
    {
        Interface.UiBuilder.Draw -= Draw;
        Interface.UiBuilder.OpenMainUi -= Open;
        Interface.UiBuilder.OpenConfigUi -= Open;
        if (ownsCommand) Commands.RemoveHandler(Command);
        windows.RemoveAllWindows();
    }
}

internal sealed class PlaqueWindow : Window
{
    private readonly AquariumCatalog catalog;
    private readonly IPluginLog log;
    private readonly Func<string, AquariumPlacement> createPlacement;
    private readonly List<Tank> tanks = [];
    private string physicalStatus = "";
    private int plaqueTabFrame = -1;
    private int selected;
    private bool canEditCatalog = true;
    private int editorMode;
    private string aquariumName = "", catalogStatus = "";

    private sealed class Tank
    {
        public AquariumInfo Info;
        public readonly AquariumPlacement Placement;
        public readonly PlaqueStore Store;
        public List<FishMemory> Entries = [];
        public string[] OverlayLines = ["No fish memories yet"];
        public PlaqueFrame Frame = PlaqueFrame.Wooden;
        public Guid? Editing;
        public bool CanSave = true;
        public string Nickname = "", Giver = "", Memory = "", Status = "";

        public Tank(AquariumInfo info, AquariumPlacement placement, PlaqueStore store, IPluginLog log)
        {
            (Info, Placement, Store) = (info, placement, store);
            try { Entries = store.Load(); Refresh(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                CanSave = false;
                Status = "Could not read this aquarium's fish list. Its file was left untouched.";
                OverlayLines = ["Fish memories unavailable"];
                log.Error(ex, "Could not load an aquarium's fish memories.");
            }
        }

        public void Refresh() => OverlayLines = Entries.Count == 0 ? ["No fish memories yet"] :
            Entries.Take(3).Select(e => Short(e.Nickname, 30))
                .Concat(Entries.Count > 3 ? [$"+ {Entries.Count - 3} more in /this aquarium"] : Array.Empty<string>()).ToArray();

        public void ClearDraft()
        {
            Editing = null;
            Nickname = Giver = Memory = Status = "";
        }
    }

    private static string Short(string value, int length) =>
        new StringInfo(value).LengthInTextElements > length
            ? new StringInfo(value).SubstringByTextElements(0, length - 1) + "..."
            : value;

    public PlaqueWindow(AquariumCatalog catalog, IPluginLog log, Func<string, AquariumPlacement> createPlacement)
        : base("Fish Memories Sharing Preview###FishMemoriesSharingPreviewPlaque")
    {
        this.catalog = catalog;
        this.log = log;
        this.createPlacement = createPlacement;
        Size = new Vector2(460, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        List<AquariumInfo> initial;
        try { initial = catalog.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            initial = [AquariumCatalog.First];
            canEditCatalog = false;
            catalogStatus = "Could not read the aquarium list. The original tank is still available.";
            log.Error(ex, "Could not load the aquarium list.");
        }
        foreach (var descriptor in initial) tanks.Add(Create(descriptor));
    }

    private Tank Create(AquariumInfo info) => new(info,
        createPlacement(catalog.AnchorPath(info.Id)), new PlaqueStore(catalog.FishPath(info.Id)), log);

    public void DrawOverlays(IObjectTable objects, IClientState client, ICondition condition)
    {
        var tank = tanks[selected];
        if (!IsOpen || plaqueTabFrame != ImGui.GetFrameCount())
        {
            if (tank.Placement.IsPlacing) tank.Placement.Cancel();
            return;
        }
        if (!tank.Placement.IsPlacing) return;
        var room = AquariumPlacement.CurrentRoom(objects, client, condition);
        tank.Placement.DrawOverlay(tank.Info.Name, tank.OverlayLines, room, objects.LocalPlayer?.Position);
    }

    public override void Draw()
    {

        if (ImGui.BeginCombo("Aquarium", tanks[selected].Info.Name))
        {
            for (var i = 0; i < tanks.Count; i++)
            {
                ImGui.PushID(tanks[i].Info.Id.ToString("N"));
                if (ImGui.Selectable(tanks[i].Info.Name, i == selected))
                {
                    if (i != selected)
                    {
                        tanks[selected].Placement.Cancel();
                        physicalStatus = "";
                    }
                    selected = i;
                    editorMode = 0;
                    catalogStatus = "";
                }
                ImGui.PopID();
            }
            ImGui.EndCombo();
        }

        if (canEditCatalog)
        {
            if (ImGui.Button("Add aquarium"))
            {
                editorMode = 1;
                aquariumName = "";
                catalogStatus = "";
            }
            ImGui.SameLine();
            if (ImGui.Button("Rename aquarium"))
            {
                editorMode = 2;
                aquariumName = tanks[selected].Info.Name;
                catalogStatus = "";
            }
            if (editorMode != 0)
            {
                ImGui.InputText("Aquarium name", ref aquariumName, 193);
                if (ImGui.Button(editorMode == 1 ? "Create aquarium" : "Save name")) SaveAquarium();
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) { editorMode = 0; catalogStatus = ""; }
            }
        }
        if (catalogStatus.Length > 0) ImGui.TextWrapped(catalogStatus);

        var tank = tanks[selected];
        ImGui.PushID(tank.Info.Id.ToString("N"));
        if (ImGui.BeginTabBar("AquariumSections"))
        {
            if (ImGui.BeginTabItem("Fish memories"))
            {
                DrawFish(tank);
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem("Stagehand plaque"))
            {
                plaqueTabFrame = ImGui.GetFrameCount();
                tank.Placement.DrawControls();
                if (!tank.Placement.IsPlacing)
                {
                    ImGui.Separator();
                    DrawPhysicalPlaque(tank);
                }
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }
        ImGui.PopID();
    }

    private void DrawFish(Tank tank)
    {
        if (tank.Entries.Count == 0) ImGui.TextUnformatted("No fish memories in this aquarium yet.");
        foreach (var entry in tank.Entries)
        {
            ImGui.PushID(entry.Id.ToString());
            if (ImGui.Button("Edit"))
            {
                tank.Editing = entry.Id;
                tank.Nickname = entry.Nickname;
                tank.Giver = entry.Giver;
                tank.Memory = entry.Memory;
                tank.Status = "";
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(entry.Nickname + (entry.Giver.Length == 0 ? "" : " | Gift from " + entry.Giver));
            ImGui.PopID();
        }
        ImGui.Separator();
        if (tank.CanSave)
        {
            ImGui.TextUnformatted(tank.Editing.HasValue ? "Edit this memory" : "Add a fish memory");
            ImGui.InputText("Nickname", ref tank.Nickname, 129);
            ImGui.InputText("Gift from", ref tank.Giver, 129);
            ImGui.InputTextMultiline("Memory", ref tank.Memory, 2049, new Vector2(-85, 70));
            if (ImGui.Button("Save")) SaveFish(tank);
            ImGui.SameLine();
            if (ImGui.Button("New fish")) tank.ClearDraft();
        }
        if (tank.Status.Length > 0) ImGui.TextWrapped(tank.Status);
    }

    private void DrawPhysicalPlaque(Tank tank)
    {
        if (ImGui.BeginCombo("Frame", tank.Frame == PlaqueFrame.Wooden ? "Wooden inlay" : "Ornate"))
        {
            if (ImGui.Selectable("Wooden inlay", tank.Frame == PlaqueFrame.Wooden)) tank.Frame = PlaqueFrame.Wooden;
            if (ImGui.Selectable("Ornate", tank.Frame == PlaqueFrame.Ornate)) tank.Frame = PlaqueFrame.Ornate;
            ImGui.EndCombo();
        }
        var saved = tank.Placement.SavedAnchor;
        var title = PhysicalPlaque.Clean(tank.Info.Name);
        var names = PhysicalPlaque.Names(tank.Entries.Select(e => e.Nickname));
        var room = AquariumPlacement.CurrentRoom(Plugin.Objects, Plugin.Client, Plugin.Conditions);
        if (saved?.Mount is null)
            ImGui.TextWrapped("Mount on surface and save the plaque position first.");
        else if (room != new AquariumPlacement.RoomKey(saved.Territory, saved.House, saved.Room))
            ImGui.TextWrapped("Enter this aquarium's original room before exporting.");
        else if (names.Length == 0 || title.Length == 0)
            ImGui.TextWrapped("Save an aquarium name and at least one fish nickname first.");
        else
        {
            ImGui.TextUnformatted("On the physical plaque:");
            ImGui.TextUnformatted(title);
            foreach (var name in names) ImGui.TextUnformatted("  " + name);
            ImGui.TextWrapped("Gift-giver and memory fields stay on this PC.");
            if (ImGui.Button("Export to Stagehand (local only)"))
            {
                try
                {
                    var configDirectory = Path.TrimEndingDirectorySeparator(Plugin.Interface.GetPluginConfigDirectory());
                    var configParent = Path.GetDirectoryName(configDirectory)
                        ?? throw new IOException("Could not locate Stagehand settings.");
                    var stageFolder = PhysicalPlaque.GetStageFolder(Path.Combine(configParent, "Stagehand.json"));
                    byte[]? inlay = null;
                    if (tank.Frame == PlaqueFrame.Wooden)
                    {
                        var model = Plugin.GameData.GetFile<Lumina.Data.Files.MdlFile>(PhysicalPlaque.Model)
                            ?? throw new InvalidDataException("The installed game model was not found.");
                        inlay = WoodenInlay.CanvasOnly(model);
                    }
                    var stage = PhysicalPlaque.Export(stageFolder, saved, title, names, tank.Frame, inlay);
                    physicalStatus = $"Saved {stage}. Open it in /stagehand and Show to check it. To share, upload it in /psync to your chosen audience using the current room. Nothing was uploaded.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    JsonException or InvalidOperationException or ArgumentException)
                {
                    physicalStatus = "Could not export. Make sure Stagehand has an existing stage folder and the plaque has valid saved placement.";
                    log.Warning("Physical plaque export failed ({Type}).", ex.GetType().Name);
                }
            }
        }
        if (physicalStatus.Length != 0) ImGui.TextWrapped(physicalStatus);
    }


    private void SaveAquarium()
    {
        var name = aquariumName.Trim();
        if (name.Length == 0 || name.Contains("##"))
        {
            catalogStatus = "Enter a name without double hash signs.";
            return;
        }
        if (tanks.Where((_, i) => editorMode == 1 || i != selected)
            .Any(t => t.Info.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            catalogStatus = "That aquarium name is already in use.";
            return;
        }

        var next = tanks.Select(t => t.Info).ToList();
        var adding = editorMode == 1;
        var info = new AquariumInfo(adding ? Guid.NewGuid() : tanks[selected].Info.Id, name);
        if (adding) next.Add(info); else next[selected] = info;
        try { catalog.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            catalogStatus = "Could not save your aquarium list.";
            log.Error(ex, "Could not save the aquarium list.");
            return;
        }
        if (adding)
        {
            tanks[selected].Placement.Cancel();
            tanks.Add(Create(info));
            selected = tanks.Count - 1;
            physicalStatus = "";
        }
        else { tanks[selected].Info = info; }
        editorMode = 0;
        catalogStatus = adding ? "Aquarium added. You can place its plaque below." : "Aquarium renamed.";
    }

    private void SaveFish(Tank tank)
    {
        if (string.IsNullOrWhiteSpace(tank.Nickname))
        {
            tank.Status = "Give your fish a nickname first.";
            return;
        }
        var entry = new FishMemory(tank.Editing ?? Guid.NewGuid(), tank.Nickname.Trim(), tank.Giver.Trim(), tank.Memory.Trim());
        var next = tank.Entries.ToList();
        var index = next.FindIndex(x => x.Id == entry.Id);
        if (index < 0) next.Add(entry); else next[index] = entry;
        try
        {
            tank.Store.Save(next);
            tank.Entries = next;
            tank.Refresh();
            tank.ClearDraft();
            tank.Status = "Memory saved on this PC.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tank.Status = "Couldn't save the memory. Your edits are still here.";
            log.Error(ex, "Could not save Fish Memories.");
        }
    }
}
