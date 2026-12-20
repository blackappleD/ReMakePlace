// 插件核心生命周期与主要流程入口。
// 负责命令注册、布局处理与染色流程调度。
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Game.NativeWrapper;
using Dalamud.Plugin;
using ECommons;
using ECommons.Automation;
using ECommons.Automation.NeoTaskManager;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using ReMakePlacePlugin.Objects;
using ReMakePlacePlugin.Util;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using ReMakePlacePlugin.Preview;
using static ReMakePlacePlugin.Memory;
using HousingFurniture = Lumina.Excel.Sheets.HousingFurniture;
using TaskManager = ECommons.Automation.NeoTaskManager.TaskManager;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType;

namespace ReMakePlacePlugin;

public class ReMakePlacePlugin : IDalamudPlugin
{
    public string Name => $"ReMakePlace Plugin v{Assembly.GetExecutingAssembly().GetName().Version}";

    private string[] commandNames = ["remakeplace", "rmp", "makeplace"];
    public PluginUi Gui { get; private set; }
    public Configuration Config { get; private set; }

    public static List<HousingItem> ItemsToPlace = new List<HousingItem>();

    public static List<HousingItem> ItemsToDye = new List<HousingItem>();

    // Function for selecting an item, usually used when clicking on one in game.        
    public delegate void SelectItemDelegate(IntPtr housingStruct, IntPtr item);
    private static HookWrapper<SelectItemDelegate> SelectItemHook = null!;

    public delegate long GetSelectedHousingItemAddressDelegate(long housingManager);
    private static HookWrapper<GetSelectedHousingItemAddressDelegate> GetSelectedHousingItemAddressHook = null!;

    public delegate void InteractWithHousingItemDelegate(long agentHousingPtr, long unk);
    private static HookWrapper<InteractWithHousingItemDelegate> InteractWithHousingItemHook = null!;

    public static bool CurrentlyPlacingItems = false;

    public static bool CurrentlyDyeingItems = false;

    public static bool OriginalPlaceAnywhere = false;

    public static bool ApplyChange = false;

    public static SaveLayoutManager LayoutManager = null!;

    public static bool logHousingDetour = false;

    internal static Location PlotLocation = new Location();

    public Layout Layout = new Layout();
    public List<HousingItem> InteriorItemList = new List<HousingItem>();
    public List<HousingItem> ExteriorItemList = new List<HousingItem>();
    public List<HousingItem> UnusedItemList = new List<HousingItem>();

    private HookWrapper<AtkUnitBase.Delegates.FireCallback> AddonFireCallbackHook = null!;
    private Stain? PreviouslySelectedStain = null;
    private bool IsSelectingDye = false;
    private List<uint> MissingDyes = new List<uint>();
    private string? LastPlotLookupError = null;

    private TaskManager TaskManager;

    public PreviewManager PreviewManager { get; private set; } = null;

    public ReMakePlacePlugin(IDalamudPluginInterface pi)
    {
        ECommonsMain.Init(pi, this);

        Config = Svc.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Save();

        Initialize();

        foreach (string commandName in commandNames)
        {
            Svc.Commands.AddHandler($"/{commandName}", new CommandInfo(CommandHandler)
            {
                HelpMessage = "打开配置窗口。"
            });
        }

        Gui = new PluginUi(this);
        Svc.ClientState.TerritoryChanged += TerritoryChanged;

        HousingData.Init(this);
        Memory.Init();
        LayoutManager = new SaveLayoutManager(this, Config);

        var taskManagerConfig = new TaskManagerConfiguration()
        {
            OnTaskException = (task, ex, ref @continue, ref abort) =>
            {
                LogError($"染色任务 '{task.Name}' 执行出错。");
                TaskManager?.Abort();
                DyeAllItems();
            },
            OnTaskTimeout = (task, ref remainingTimeMs) =>
            {
                LogError($"染色任务 '{task.Name}' 超时。");
                TaskManager?.Abort();
                DyeAllItems();
            },
            AbortOnError = false,
            AbortOnTimeout = false,
            TimeLimitMS = 2000,
        };

        TaskManager = new TaskManager(taskManagerConfig);
        
        PreviewManager = new PreviewManager(this);

        Svc.Log.Info($"ReMakePlace Plugin v{Assembly.GetExecutingAssembly().GetName().Version} initialized");
    }

    public unsafe void Initialize()
    {
        SelectItemHook = HookManager.Hook<SelectItemDelegate>("48 85 D2 0F 84 ?? ?? ?? ?? 53 41 56 48 83 EC ?? 48 89 6C 24", SelectItemDetour);

        PlaceItemHook = HookManager.Hook<PlaceItemDelegate>("48 89 5C 24 10 48 89 74  24 18 57 48 83 EC 20 4c 8B 41 18 33 FF 0F B6 F2", PlaceItemDetour);

        GetGameObjectHook = HookManager.Hook<GetObjectDelegate>("E8 ?? ?? ?? ?? EB ?? 48 3D", GetGameObject);

        GetObjectFromIndexHook = HookManager.Hook<GetActiveObjectDelegate>("E8 ?? ?? ?? ?? EB ?? 41 0F B7 D0", GetObjectFromIndex);

        GetYardIndexHook = HookManager.Hook<GetIndexDelegate>("E8 ?? ?? ?? ?? 44 0F B7 D8", GetYardIndex);

        // Dyeing management (Auto Confirm Dyeing Prompt (MiragePrismMiragePlateConfirm) & Select previous dye (ColorantColoring))
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, new[] { "MiragePrismMiragePlateConfirm", "ColorantColoring" }, OnPostSetupDyeConfirm);

        AddonFireCallbackHook = HookManager.HookAddress<AtkUnitBase.Delegates.FireCallback>(AtkUnitBase.Addresses.FireCallback.Value, FireCallbackDetour);

        InteractWithHousingItemHook = HookManager.Hook<InteractWithHousingItemDelegate>("48 85 D2 0F 84 ?? ?? ?? ?? 56 57 48 83 EC ?? 0F B6 81", InteractWithHousingItemDetour);
        GetSelectedHousingItemAddressHook = HookManager.Hook<GetSelectedHousingItemAddressDelegate>("E8 ?? ?? ?? ?? 48 85 C0 75 ?? E8 ?? ?? ?? ?? 48 8B C8 E8 ?? ?? ?? ?? 84 C0 75 ?? E8 ?? ?? ?? ?? 48 8B C8 E8 ?? ?? ?? ?? 8B 8B", GetSelectedHousingItemAddressDetour);
    }

    public void Dispose()
    {
        PreviewManager.Dispose();
        Gui?.Dispose();

        Svc.ClientState.TerritoryChanged -= TerritoryChanged;
        foreach (string commandName in commandNames)
        {
            Svc.Commands.RemoveHandler($"/{commandName}");
        }

        Svc.AddonLifecycle.UnregisterListener(OnPostSetupDyeConfirm);

        HookManager.Dispose();

        ECommonsMain.Dispose();
    }

    private unsafe long GetSelectedHousingItemAddressDetour(long housingManager)
    {
        return GetSelectedHousingItemAddressHook.Original(housingManager);
    }

    private unsafe void InteractWithHousingItemDetour(long agentHousingPtr, long unk)
    {
        InteractWithHousingItemHook.Original(agentHousingPtr, unk);
    }

    private unsafe void InteractWithSelectedItem()
    {
        var agentHousing = Framework.Instance()->GetUIModule()->GetAgentModule()->GetAgentByInternalId(AgentId.Housing);
        var housingManager = HousingManager.Instance();

        var stuff = GetSelectedHousingItemAddressHook.Original((long)housingManager);
        if (stuff == 0)
        {
            LogError("未选中要交互的物品。");
            return;
        }

        InteractWithHousingItemHook.Original((long)agentHousing, stuff);
    }

    /// <summary>
    /// Hook the FireCallback method to capture dye selection from the ColorantColoring addon.<br/>
    /// Used to know what dye the user selected last, so we can re-select it when re-opening the dye window later.
    /// </summary>
    private unsafe bool FireCallbackDetour(AtkUnitBase* addonPtr, uint valueCount, AtkValue* values, bool close)
    {
        var ret = AddonFireCallbackHook.Original(addonPtr, valueCount, values, close);

        var addonName = addonPtr->NameString;
        if (addonName != "ColorantColoring")
            return ret;

        if (IsSelectingDye)
            return ret;

        // From SimpleTweaks from Caraxi: https://github.com/Caraxi/SimpleTweaksPlugin/blob/main/Debugging/AddonDebug.cs#L358-L412
        var atkValueList = new List<object>();
        try
        {
            var a = values;
            for (var i = 0; i < valueCount; i++)
            {
                switch (a->Type)
                {
                    case AtkValueType.Int:
                        {
                            atkValueList.Add(a->Int);
                            break;
                        }
                    case AtkValueType.String:
                        {
                            atkValueList.Add(Marshal.PtrToStringUTF8(new IntPtr(a->String)) ?? string.Empty);
                            break;
                        }
                    case AtkValueType.UInt:
                        {
                            atkValueList.Add(a->UInt);
                            break;
                        }
                    case AtkValueType.Bool:
                        {
                            atkValueList.Add(a->Byte != 0);
                            break;
                        }
                    default:
                        {
                            atkValueList.Add($"Unknown Type: {a->Type}");
                            break;
                        }
                }
                a++;
            }
        }
        catch
        {
            return ret;
        }

        if (atkValueList.Count <= 0 || atkValueList[0] is not int callbackFirstValue || callbackFirstValue != 5)
            return ret;

        if (atkValueList.Count < 2 || atkValueList[2] is not int)
            return ret;

        var stainId = (int)atkValueList[2];

        var stainSheet = Svc.Data.GetExcelSheet<Stain>();
        if (stainSheet == null)
            return ret;

        if (stainSheet.TryGetRow((uint)stainId, out var stain))
            PreviouslySelectedStain = stain;

        return ret;
    }

    public void OnPostSetupDyeConfirm(AddonEvent type, AddonArgs args)
    {
        if (!Memory.Instance.IsHousingMode())
            return;

        switch (args.AddonName)
        {
            case "MiragePrismMiragePlateConfirm":
                {
                    if (!CurrentlyDyeingItems && !Config.AutoConfirmDye)
                        return;

                    Svc.Framework.RunOnFrameworkThread(AutoConfirmDyePrompt);
                    return;
                }
            case "ColorantColoring":
                {
                    if (!Config.SelectPreviousDye)
                        return;

                    Svc.Framework.RunOnFrameworkThread(SelectPreviousShade);
                    return;
                }
            default:
                return;
        }
    }

    public unsafe bool AutoConfirmDyePrompt()
    {
        if (IsAddonReady("MiragePrismMiragePlateConfirm", out var dyeConfirmAddon))
        {
            Callback.Fire(dyeConfirmAddon, true, 0);
            return true;
        }
        return false;
    }

    public unsafe void SelectPreviousShade()
    {
        if (CurrentlyDyeingItems || PreviouslySelectedStain == null)
            return;

        IsSelectingDye = true;

        if (IsAddonReady("ColorantColoring", out var colorantColoringAddon))
        {
            var callback = StainCallbackHelper.GetCallbackValuesForStain(PreviouslySelectedStain.Value);
            if (callback == null)
            {
                IsSelectingDye = false;
                return;
            }

            Callback.Fire(colorantColoringAddon, true, callback.Value.Shade.GetCallbackValues());

            Svc.Framework.RunOnTick(SelectPreviousDye, TimeSpan.FromMilliseconds(100));
        }
        else
        {
            IsSelectingDye = false;
        }
    }

    public unsafe void SelectPreviousDye()
    {
        try
        {
            if (CurrentlyDyeingItems || PreviouslySelectedStain == null)
                return;

            if (IsAddonReady("ColorantColoring", out var colorantColoringAddon))
            {
                var callback = StainCallbackHelper.GetCallbackValuesForStain(PreviouslySelectedStain.Value);
                if (callback == null)
                    return;

                Callback.Fire(colorantColoringAddon, true, callback.Value.Stain.GetCallbackValues());
            }
        }
        finally
        {
            IsSelectingDye = false;
        }
    }

    public delegate void PlaceItemDelegate(IntPtr housingStruct, IntPtr item);
    private static HookWrapper<PlaceItemDelegate> PlaceItemHook = null!;
    unsafe static public void PlaceItemDetour(IntPtr housing, IntPtr item)
    {
        /*
        The call made by the XIV client has some strange behaviour.
        It can either place the item pointer passed to it or it retrieves the activeItem from the housing object.
        I had previously speculated that this lead to crashes when I implemented this and Jaws coppied it but better memory management seems to ave resolved the issue.
        Updated to use the actual item since we handle them more safely elsewhere.
        */
        Svc.Log.Debug($"item detour housing {housing + 24}");
        Svc.Log.Debug($"item detour item {item}");
        PlaceItemHook.Original(housing, item);
    }
    unsafe static public void PlaceItem(IntPtr item)
    {
        PlaceItemDetour((IntPtr)Memory.Instance.HousingStructure, item);
    }


    internal delegate ushort GetIndexDelegate(byte plotNumber, ushort inventoryIndex);
    internal static HookWrapper<GetIndexDelegate> GetYardIndexHook = null!;
    internal static ushort GetYardIndex(byte plotNumber, ushort inventoryIndex)
    {
        var result = GetYardIndexHook.Original(plotNumber, inventoryIndex);
        return result;
    }

    internal delegate IntPtr GetActiveObjectDelegate(IntPtr ObjList, uint index);

    internal static IntPtr GetObjectFromIndex(IntPtr ObjList, uint index)
    {
        var result = GetObjectFromIndexHook.Original(ObjList, index);
        return result;
    }

    internal delegate IntPtr GetObjectDelegate(IntPtr ObjList, ushort index);
    internal static HookWrapper<GetObjectDelegate> GetGameObjectHook = null!;
    internal static HookWrapper<GetActiveObjectDelegate> GetObjectFromIndexHook = null!;

    internal static IntPtr GetGameObject(IntPtr ObjList, ushort index)
    {
        return GetGameObjectHook.Original(ObjList, index);
    }

    unsafe static public void SelectItemDetour(IntPtr housing, IntPtr item)
    {
        SelectItemHook.Original(housing, item);
    }

    unsafe static public void SelectItem(IntPtr item)
    {
        SelectItemDetour((IntPtr)Memory.Instance.HousingStructure, item);
    }

    // 室外家具超出地块可布置范围时，游戏会提示“无法布置到这个位置”。
    // 每轮摆完后核对实际位置，失败的家具向地块中心每次挪 RetryStep 米重试。
    private const int MaxPlaceRetries = 4;
    private const float RetryStep = 0.25f;
    private static readonly List<HousingItem> AttemptedItems = new();
    private static readonly Dictionary<HousingItem, int> PlaceRetries = new();

    public unsafe void RecursivelyPlaceItems()
    {
        var aborted = false;

        try
        {
            while (ItemsToPlace.Count > 0)
            {
                if (!Memory.Instance.CanEditItem())
                {
                    LogError($"已退出旋转布局模式，剩余 {ItemsToPlace.Count} 件未摆放");
                    ItemsToPlace.Clear();
                    aborted = true;
                    break;
                }

                var item = ItemsToPlace.First();
                ItemsToPlace.RemoveAt(0);

                if (item.ItemStruct == IntPtr.Zero) continue;

                if (item.CorrectLocation && item.CorrectRotation)
                {
                    if (!PlaceRetries.ContainsKey(item))
                        Log($"{item.Name} 已正确摆放");
                    continue;
                }

                Svc.Framework.RunOnTick(RecursivelyPlaceItems, TimeSpan.FromMilliseconds(Config.LoadInterval));

                AttemptedItems.Add(item);
                SetItemPosition(item);
                return;
            }

            if (!aborted && AttemptedItems.Count > 0 && Memory.Instance.GetCurrentTerritory() == HousingArea.Outdoors)
            {
                // 留出时间等服务器确认最后一件的摆放结果
                Svc.Framework.RunOnTick(VerifyPlacedItems, TimeSpan.FromMilliseconds(Math.Max(1000, Config.LoadInterval)));
                return;
            }
        }
        catch (Exception e)
        {
            LogError($"错误: {e.Message}", e.StackTrace);
        }

        Cleanup();
    }

    private void VerifyPlacedItems()
    {
        try
        {
            if (!Memory.Instance.CanEditItem())
            {
                LogError("已退出旋转布局模式，未完成摆放核对");
                Cleanup();
                return;
            }

            MatchLayout();

            foreach (var item in AttemptedItems)
            {
                if (item.ItemStruct == IntPtr.Zero) continue;

                PlaceRetries.TryGetValue(item, out var retries);

                if (item.CorrectLocation)
                {
                    if (retries > 0)
                        Log($"{item.Name} 原位置超出可布置范围，已向内挪动 {retries * RetryStep:0.##} 米");
                    continue;
                }

                if (retries >= MaxPlaceRetries)
                {
                    LogError($"{item.Name} 向内挪动 {retries * RetryStep:0.##} 米后仍无法布置，已跳过，请手动调整");
                    continue;
                }

                PlaceRetries[item] = retries + 1;
                MoveTowardPlotCenter(item, RetryStep);
                ItemsToPlace.Add(item);
            }

            AttemptedItems.Clear();
        }
        catch (Exception e)
        {
            LogError($"错误: {e.Message}", e.StackTrace);
            ItemsToPlace.Clear();
            AttemptedItems.Clear();
        }

        RecursivelyPlaceItems();
    }

    private static void MoveTowardPlotCenter(HousingItem item, float distance)
    {
        // 室外坐标以地块中心为原点，只沿水平方向内移，高度不变
        var horizontal = new Vector2(item.X, item.Z);
        var length = horizontal.Length();
        if (length <= distance) return;

        horizontal *= (length - distance) / length;
        item.X = horizontal.X;
        item.Z = horizontal.Y;
    }

    private static void Cleanup()
    {
        Memory.Instance.SetPlaceAnywhere(OriginalPlaceAnywhere);
        CurrentlyPlacingItems = false;
        AttemptedItems.Clear();
        PlaceRetries.Clear();
        Log("布局应用完成");
    }

    unsafe public static void SetItemPosition(HousingItem rowItem)
    {
        if (!Memory.Instance.CanEditItem())
        {
            LogError("未处于旋转布局模式，无法设置位置");
            return;
        }

        if (rowItem.ItemStruct == IntPtr.Zero) return;

        Log("正在摆放 " + rowItem.Name);

        logHousingDetour = true;
        ApplyChange = true;

        SelectItem(rowItem.ItemStruct);

        PlaceItemInternal(rowItem);

        Svc.Log.Debug($"{rowItem.GetLocation()}");
        rowItem.CorrectLocation = true;
        rowItem.CorrectRotation = true;
    }

    public static void PlaceItemInternal(HousingItem rowItem)
    {
        var MemInstance = Memory.Instance;

        Vector3 position = new Vector3(rowItem.X, rowItem.Y, rowItem.Z);
        Vector3 rotation = new Vector3();

        rotation.Y = (float)(rowItem.Rotate * 180 / Math.PI);

        if (MemInstance.GetCurrentTerritory() == Memory.HousingArea.Outdoors)
        {
            var rotateVector = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -PlotLocation.rotation);
            position = Vector3.Transform(position, rotateVector) + PlotLocation.ToVector();
            rotation.Y = (float)((rowItem.Rotate - PlotLocation.rotation) * 180 / Math.PI);
        }
        MemInstance.WritePosition(position);
        MemInstance.WriteRotation(rotation);

        PlaceItem(rowItem.ItemStruct);
    }

    public void ApplyLayout(bool placeItemsOnly = false)
    {
        if (CurrentlyPlacingItems)
        {
            Log("正在摆放中");
            return;
        }

        CurrentlyPlacingItems = true;
        Log($"正在应用布局，间隔为 {Config.LoadInterval}ms");

        ItemsToPlace.Clear();
        AttemptedItems.Clear();
        PlaceRetries.Clear();

        List<HousingItem> placedLast = new List<HousingItem>();

        List<HousingItem> toBePlaced;

        if (Memory.Instance.GetCurrentTerritory() == Memory.HousingArea.Indoors)
        {
            toBePlaced = new List<HousingItem>();
            foreach (var houseItem in InteriorItemList)
            {
                if (IsSelectedFloor(houseItem.Y))
                {
                    toBePlaced.Add(houseItem);
                }
            }
        }
        else
        {
            toBePlaced = new List<HousingItem>(ExteriorItemList);
        }

        foreach (var item in toBePlaced)
        {
            if (item.IsTableOrWallMounted)
            {
                placedLast.Add(item);
            }
            else
            {
                ItemsToPlace.Add(item);
            }
        }

        ItemsToPlace.AddRange(placedLast);


        if (Memory.Instance.GetCurrentTerritory() == Memory.HousingArea.Outdoors)
        {
            if (!GetPlotLocation())
            {
                CurrentlyPlacingItems = false;
                return;
            }
        }

        OriginalPlaceAnywhere = Memory.Instance.GetPlaceAnywhere();
        Memory.Instance.SetPlaceAnywhere(true);

        if (placeItemsOnly)
        {

        }
        else
        {
            RecursivelyPlaceItems();
        }
    }

    public void ApplyDyes()
    {
        if (CurrentlyDyeingItems)
        {
            Log("正在染色中");
            return;
        }

        CurrentlyDyeingItems = true;
        Log($"正在应用染色，间隔为 {Config.LoadInterval}ms");

        ItemsToDye.Clear();

        List<HousingItem> toBeDyed;

        if (Memory.Instance.GetCurrentTerritory() == Memory.HousingArea.Indoors)
        {
            toBeDyed = new List<HousingItem>();
            foreach (var houseItem in InteriorItemList)
            {
                if (IsSelectedFloor(houseItem.Y) && !houseItem.DyeMatch && !houseItem.IsMaterial)
                {
                    toBeDyed.Add(houseItem);
                }
            }
        }
        else
        {
            toBeDyed = new List<HousingItem>();
            foreach (var houseItem in ExteriorItemList)
            {
                if (!houseItem.DyeMatch && !houseItem.IsMaterial)
                {
                    toBeDyed.Add(houseItem);
                }
            }
        }

        ItemsToDye.AddRange(toBeDyed);

        if (ItemsToDye.Count == 0)
        {
            Log("没有需要染色的物品");
            CurrentlyDyeingItems = false;
            return;
        }

        Log($"找到 {ItemsToDye.Count} 个需要染色的物品");

        DyeAllItems();
    }

    public unsafe void DyeAllItems()
    {
        try
        {
            if (ItemsToDye.Count == 0)
            {
                CurrentlyDyeingItems = false;
                Log("染色完成");

                if (IsAddonReady("ColorantColoring", out var addon))
                    Callback.Fire(addon, true, 2);

                if (IsAddonReady("MiragePrismMiragePlateConfirm", out var confirmAddon))
                    Callback.Fire(confirmAddon, true, -1);

                MissingDyes.Clear();

                return;
            }

            var item = ItemsToDye.First();
            ItemsToDye.RemoveAt(0);

            SetItemDye(item);
        }
        catch (Exception e)
        {
            LogError($"错误: {e.Message}", e.StackTrace);
            CurrentlyDyeingItems = false;
            Log("染色完成，但出现错误");
        }
    }

    public unsafe void StopDyeingItems()
    {
        try
        {
            ItemsToDye.Clear();
            TaskManager.Abort();
            CurrentlyDyeingItems = false;

            // Close any open dye addons
            if (IsAddonReady("ColorantColoring", out var colorantAddon))
                Callback.Fire(colorantAddon, true, 2);

            if (IsAddonReady("MiragePrismMiragePlateConfirm", out var confirmAddon))
                Callback.Fire(confirmAddon, true, -1);

            MissingDyes.Clear();

            Log("染色流程已停止");
        }
        catch (Exception e)
        {
            LogError($"停止染色流程时出错: {e.Message}", e.StackTrace);
        }
    }

    unsafe public void SetItemDye(HousingItem rowItem)
    {
        if (!Memory.Instance.CanDyeItem())
        {
            LogError("未处于家具染色模式，无法染色");
            StopDyeingItems();
            return;
        }

        if (rowItem.ItemStruct == IntPtr.Zero)
        {
            DyeAllItems();
            return;
        }

        if (rowItem.DyeMatch)
        {
            Log($"{rowItem.Name} 已正确染色");
            DyeAllItems();
            return;
        }

        if (RareStains.RareStainIds.Contains(rowItem.Stain) && !Config.UseRareStains)
        {
            Log($"{rowItem.Name} 使用稀有染料，已跳过");
            DyeAllItems();
            return;
        }

        if (MissingDyes.Contains(rowItem.Stain))
        {
            Log($"缺少 {rowItem.Name} 的染料，已跳过");
            DyeAllItems();
            return;
        }

        Stain stain;
        if (!Svc.Data.GetExcelSheet<Stain>().TryGetRow(rowItem.Stain, out stain))
        {
            DyeAllItems();
            return;
        }

        Log($"正在染色 {rowItem.Name}");

        // Check if dye addon is open, if yes close it, if not continue
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
                Callback.Fire(addon, true, 2);

            return true;
        }, "Close Dye addon if open");

        TaskManager.Enqueue(() => SelectItem(rowItem.ItemStruct), "SelectItem");
        TaskManager.EnqueueDelay(100);
        TaskManager.Enqueue(InteractWithSelectedItem, "Interact with previously selected Item");
        TaskManager.Enqueue(() => IsAddonReady("ColorantColoring", out var a), "Wait for Dye addon");
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
            {
                var callback = StainCallbackHelper.GetCallbackValuesForStain(stain);
                if (callback == null)
                    return false;

                Callback.Fire(addon, true, callback.Value.Shade.GetCallbackValues());
                return true;
            }
            return false;
        }, "Select Shade");
        TaskManager.EnqueueDelay(100);
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
            {
                var callback = StainCallbackHelper.GetCallbackValuesForStain(stain);
                if (callback == null)
                    return false;

                Callback.Fire(addon, true, callback.Value.Stain.GetCallbackValues());
                return true;
            }
            return false;
        }, "Select Dye");

        // Check if "Dye" button is greyed, if yes skip item
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
            {
                try
                {
                    var nineGridNode = GenericHelpers.GetNodeByIDChain(addon->RootNode, 1, 64, 68, 3)->GetAsAtkNineGridNode();
                    if (nineGridNode->Color.RGBA == 0xFFFFFFB2)
                    {
                        // Dye button is disabled, skip item
                        Log($"{rowItem.Name} 的染色按钮不可用，已跳过。");
                        TaskManager.Abort();
                        DyeAllItems();
                        return true;
                    }
                    else
                    {
                        return true;
                    }
                }
                catch (Exception)
                {
                    Log($"{rowItem.Name} 的染色按钮不可用，已跳过。");
                    TaskManager.Abort();
                    DyeAllItems();
                    return true;
                }
            }
            return false;
        }, "Check if Dye button is disabled");

        // Check if red "x" is visible, if yes skip item because it means we don't have enough dye.
        // Otherwise, click "Dye" button
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
            {
                try
                {
                    var indexOfDye = stain.SubOrder - 1;
                    var nodeIndex = indexOfDye == 0 ? 2 : 21000 + indexOfDye;

                    var redCrossImageNode = GenericHelpers.GetNodeByIDChain(addon->RootNode, 1, 22, 34, nodeIndex, 2, 4)->GetAsAtkImageNode();
                    if (redCrossImageNode->IsVisible())
                    {
                        Log($"{rowItem.Name} 染料不足。");
                        MissingDyes.Add(stain.RowId);
                        TaskManager.Abort();
                        DyeAllItems();
                        return true;
                    }
                    else
                    {
                        Callback.Fire(addon, true, 0);
                        return true;
                    }
                }
                catch (Exception)
                {
                    Log($"{rowItem.Name} 染料不足。");
                    MissingDyes.Add(stain.RowId);
                    TaskManager.Abort();
                    DyeAllItems();
                    return true;
                }
            }
            return false;
        }, "Check if player has enough dye, if yes click Dye button");

        TaskManager.EnqueueDelay(100);

        // Check if dye addon is still open, if yes close it, if not rowItem.DyeMatch = true;
        TaskManager.Enqueue(() =>
        {
            if (IsAddonReady("ColorantColoring", out var addon))
                Callback.Fire(addon, true, 2);

            return true;
        }, "Close Dye addon or mark item as dyed");

        // Wait configured delay (Min 100ms)
        TaskManager.EnqueueDelay(Math.Max(Config.LoadInterval, 100));

        TaskManager.Enqueue(() =>
        {
            DyeAllItems();
            return true;
        }, "Process next item");
    }

    public unsafe bool IsAddonReady(string addonName, out AtkUnitBase* addonPtr)
    {
        AtkUnitBasePtr addonFromName = Svc.GameGui.GetAddonByName(addonName);
        if (addonFromName == IntPtr.Zero)
        {
            addonPtr = null;
            return false;
        }

        var addon = (AtkUnitBase*)addonFromName.Address;

        if (!GenericHelpers.IsAddonReady(addon))
        {
            addonPtr = null;
            return false;
        }

        addonPtr = addon;
        return true;
    }

    public bool MatchItem(HousingItem item, uint itemKey)
    {
        if (item.ItemStruct != IntPtr.Zero) return false;       // this item is already matched. We can skip

        return item.ItemKey == itemKey && IsSelectedFloor(item.Y);
    }

    public unsafe bool MatchExactItem(HousingItem item, uint itemKey, HousingGameObject obj)
    {
        if (!MatchItem(item, itemKey)) return false;

        if (item.Stain != obj.color) return false;

        var matNumber = obj.Item->MaterialManager->MaterialSlot1;

        if (item.MaterialItemKey == 0 && matNumber == 0) return true;
        else if (item.MaterialItemKey != 0 && matNumber == 0) return false;

        var matItemKey = HousingData.Instance.GetMaterialItemKey(item.ItemKey, matNumber);
        if (matItemKey == 0) return true;

        return matItemKey == item.MaterialItemKey;
    }

    public unsafe void MatchLayout()
    {

        List<HousingGameObject>? allObjects = null;
        Memory Mem = Memory.Instance;

        Quaternion rotateVector = new();
        var currentTerritory = Mem.GetCurrentTerritory();

        switch (currentTerritory)
        {
            case HousingArea.Indoors:
                Mem.TryGetNameSortedHousingGameObjectList(out allObjects);
                InteriorItemList.ForEach(item =>
                {
                    item.ItemStruct = IntPtr.Zero;
                });
                break;

            case HousingArea.Outdoors:
                if (!GetPlotLocation())
                    return;
                allObjects = Mem.GetExteriorPlacedObjects();
                ExteriorItemList.ForEach(item =>
                {
                    item.ItemStruct = IntPtr.Zero;
                });
                rotateVector = Quaternion.CreateFromAxisAngle(Vector3.UnitY, PlotLocation.rotation);
                break;
            case HousingArea.Island:
                Mem.TryGetIslandGameObjectList(out allObjects);
                ExteriorItemList.ForEach(item =>
                {
                    item.ItemStruct = IntPtr.Zero;
                });
                break;
        }

        if (allObjects == null)
            return;

        List<HousingGameObject> unmatched = new List<HousingGameObject>();

        // first we find perfect match
        foreach (var gameObject in allObjects)
        {
            if (!IsSelectedFloor(gameObject.Y)) continue;

            uint furnitureKey = gameObject.housingRowId;
            HousingItem? houseItem = null;

            Vector3 localPosition = new Vector3(gameObject.X, gameObject.Y, gameObject.Z);
            float localRotation = gameObject.rotation;

            if (currentTerritory == HousingArea.Indoors)
            {
                var furniture = Svc.Data.GetExcelSheet<HousingFurniture>().GetRow(furnitureKey);
                var itemKey = furniture.Item.Value.RowId;
                houseItem = Utils.GetNearestHousingItem(
                    InteriorItemList.Where(item => MatchExactItem(item, itemKey, gameObject)),
                    localPosition
                );
            }
            else
            {
                if (currentTerritory == HousingArea.Outdoors)
                {
                    localPosition = Vector3.Transform(localPosition - PlotLocation.ToVector(), rotateVector);
                    localRotation += PlotLocation.rotation;
                }

                var furniture = Svc.Data.GetExcelSheet<HousingYardObject>().GetRow(furnitureKey);
                var itemKey = furniture.Item.Value.RowId;
                houseItem = Utils.GetNearestHousingItem(
                    ExteriorItemList.Where(item => MatchExactItem(item, itemKey, gameObject)),
                    localPosition
                );

            }

            if (houseItem == null)
            {
                unmatched.Add(gameObject);
                continue;
            }

            // check if it's already correctly placed & rotated
            var locationError = houseItem.GetLocation() - localPosition;
            houseItem.CorrectLocation = locationError.Length() < 0.00001;

            // check for -180 and 180 - also 0
            float absRotation = Math.Abs(localRotation) + Math.Abs(houseItem.Rotate);
            houseItem.CorrectRotation =
                Math.Abs(localRotation - houseItem.Rotate) < 0.001 ||
                Math.Abs(absRotation - 2 * Math.PI) < 0.001 ||
                absRotation < 0.001;

            // Check if dye/material matches
            houseItem.DyeMatch = true;
            if (houseItem.Stain != gameObject.color)
            {
                houseItem.DyeMatch = false;
            }
            else if (houseItem.MaterialItemKey != 0)
            {
                var matNumber = gameObject.Item->MaterialManager->MaterialSlot1;
                var matItemKey = HousingData.Instance.GetMaterialItemKey(houseItem.ItemKey, matNumber);
                if (matItemKey != houseItem.MaterialItemKey)
                {
                    houseItem.DyeMatch = false;
                }
            }

            houseItem.ItemStruct = (IntPtr)gameObject.Item;
        }

        UnusedItemList.Clear();

        // then we match even if the dye doesn't fit
        foreach (var gameObject in unmatched)
        {

            uint furnitureKey = gameObject.housingRowId;
            HousingItem? houseItem = null;

            Item item;
            Vector3 localPosition = new Vector3(gameObject.X, gameObject.Y, gameObject.Z);
            float localRotation = gameObject.rotation;

            if (currentTerritory == HousingArea.Indoors)
            {
                var furniture = Svc.Data.GetExcelSheet<HousingFurniture>().GetRow(furnitureKey);
                item = furniture.Item.Value;
                houseItem = Utils.GetNearestHousingItem(
                    InteriorItemList.Where(hItem => MatchItem(hItem, item.RowId)),
                    new Vector3(gameObject.X, gameObject.Y, gameObject.Z)
                );
            }
            else
            {
                if (currentTerritory == HousingArea.Outdoors)
                {
                    localPosition = Vector3.Transform(localPosition - PlotLocation.ToVector(), rotateVector);
                    localRotation += PlotLocation.rotation;
                }
                var furniture = Svc.Data.GetExcelSheet<HousingYardObject>().GetRow(furnitureKey);
                item = furniture.Item.Value;
                houseItem = Utils.GetNearestHousingItem(
                    ExteriorItemList.Where(hItem => MatchItem(hItem, item.RowId)),
                    localPosition
                );
            }
            if (houseItem == null)
            {
                var unmatchedItem = new HousingItem(
                item,
                gameObject.color,
                gameObject.X,
                gameObject.Y,
                gameObject.Z,
                gameObject.rotation);
                UnusedItemList.Add(unmatchedItem);
                continue;
            }

            // check if it's already correctly placed & rotated
            var locationError = houseItem.GetLocation() - localPosition;
            houseItem.CorrectLocation = locationError.LengthSquared() < 0.0001;
            houseItem.CorrectRotation = localRotation - houseItem.Rotate < 0.001;

            // Check if dye/material matches  
            houseItem.DyeMatch = false;
            if (houseItem.Stain == gameObject.color)
            {
                if (houseItem.MaterialItemKey == 0)
                {
                    houseItem.DyeMatch = true;
                }
                else
                {
                    var matNumber = gameObject.Item->MaterialManager->MaterialSlot1;
                    var matItemKey = HousingData.Instance.GetMaterialItemKey(houseItem.ItemKey, matNumber);
                    if (matItemKey == houseItem.MaterialItemKey)
                    {
                        houseItem.DyeMatch = true;
                    }
                }
            }

            houseItem.ItemStruct = (IntPtr)gameObject.Item;

        }

    }

    public unsafe bool GetPlotLocation()
    {
        var mgr = Memory.Instance.HousingModule->outdoorTerritory;
        var territoryId = Memory.Instance.GetTerritoryTypeId();

        if (!Svc.Data.GetExcelSheet<TerritoryType>().TryGetRow(territoryId, out var row))
            return LogPlotError($"无法识别区域: {territoryId}");

        var placeName = row.Name.ToString();
        byte currentPlot = (byte)(mgr->Plot + 1);

        // overflow, implies we're not in a plot.
        if (currentPlot == 0)
            return LogPlotError("当前不在地块内！");

        if (!Plots.Map.TryGetValue(placeName, out var plotMap))
            return LogPlotError($"缺少区域地图数据: {placeName}");

        var plotKey = currentPlot;
        if (!plotMap.TryGetValue(plotKey, out var location))
            return LogPlotError($"未找到地块信息: {placeName} #{plotKey}");

        LastPlotLookupError = null;
        PlotLocation = location;
        return true;
    }

    private bool LogPlotError(string message)
    {
        if (LastPlotLookupError != message)
        {
            LogError(message);
            LastPlotLookupError = message;
        }
        return false;
    }


    public unsafe void LoadExterior()
    {

        SaveLayoutManager.LoadExteriorFixtures();

        ExteriorItemList.Clear();

        var mgr = Memory.Instance.HousingModule->outdoorTerritory;

        if (!GetPlotLocation())
            return;

        var rotateVector = Quaternion.CreateFromAxisAngle(Vector3.UnitY, PlotLocation.rotation);

        switch (PlotLocation.size)
        {
            case "s":
                Layout.houseSize = "Small";
                break;
            case "m":
                Layout.houseSize = "Medium";
                break;
            case "l":
                Layout.houseSize = "Large";
                break;

        }

        Layout.exteriorScale = 1;
        Layout.properties["entranceLayout"] = PlotLocation.entranceLayout;

        // 庭院背包只对应自己的地块；参观他人庭院时改为扫描场景中的室外物体（移植自 DisPlace）。
        if (!LoadExteriorFromInventory(mgr, rotateVector))
        {
            ExteriorItemList.Clear();
            LoadExteriorFromWorldObjects(mgr, rotateVector);
        }

        Config.Save();
    }

    /// <summary>
    /// 从庭院背包读取当前地块的家具。背包与当前地块对不上（如在他人庭院）时返回 false。
    /// </summary>
    private unsafe bool LoadExteriorFromInventory(HousingObjectManager* mgr, Quaternion rotateVector)
    {
        var objectListAddr = (IntPtr)(&mgr->ObjectList);
        var activeObjList = (IntPtr)(mgr->Objects) - 0x08;

        // 用场景中能找到的物体校验背包物品，至少一件对上且没有对不上的，才认为背包属于当前地块。
        var verified = 0;

        // in hopes of more slots again in the future...
        var exteriorItemInventories = new[]
        {
            (InventoryType.HousingExteriorPlacedItems, 0),
            (InventoryType.HousingExteriorPlacedItems2, 40)
        };

        foreach (var (exteriorItemInventory, offset) in exteriorItemInventories)
        {
            var exteriorItemContainer = Memory.GetContainer(exteriorItemInventory);
            if (exteriorItemContainer == null) continue;

            for (int i = 0; i < exteriorItemContainer->Size; i++)
            {
                var item = exteriorItemContainer->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;

                if (!Svc.Data.GetExcelSheet<Item>().TryGetRow(item->ItemId, out var itemRow)) continue;

                var itemInfoIndex = GetYardIndex(mgr->Plot, (ushort)(i + offset));

                var itemInfo = HousingObjectManager.GetItemInfo(mgr, itemInfoIndex);
                if (itemInfo == null)
                {
                    continue;
                }

                var location = new Vector3(itemInfo->Position.X, itemInfo->Position.Y, itemInfo->Position.Z);

                var newLocation = Vector3.Transform(location - PlotLocation.ToVector(), rotateVector);

                var housingItem = new HousingItem(
                    itemRow,
                    item->Stains[0],
                    newLocation.X,
                    newLocation.Y,
                    newLocation.Z,
                    itemInfo->Rotation + PlotLocation.rotation
                );

                var gameObj = (HousingGameObject*)GetObjectFromIndex(activeObjList, (uint)itemInfo->Index);

                if (gameObj == null)
                {
                    gameObj = (HousingGameObject*)GetGameObject(objectListAddr, itemInfoIndex);

                    if (gameObj != null)
                    {

                        location = new Vector3(gameObj->X, gameObj->Y, gameObj->Z);

                        newLocation = Vector3.Transform(location - PlotLocation.ToVector(), rotateVector);

                        housingItem.X = newLocation.X;
                        housingItem.Y = newLocation.Y;
                        housingItem.Z = newLocation.Z;
                    }
                }

                if (gameObj != null)
                {
                    if (Svc.Data.GetExcelSheet<HousingYardObject>().TryGetRow(gameObj->housingRowId, out var yardObject))
                    {
                        if (yardObject.Item.RowId != item->ItemId)
                        {
                            Svc.Log.Debug($"庭院背包与当前地块不一致: 背包 {item->ItemId}，场景 {yardObject.Item.RowId}");
                            return false;
                        }
                        verified++;
                    }

                    housingItem.ItemStruct = (IntPtr)gameObj->Item;
                }

                ExteriorItemList.Add(housingItem);
            }
        }

        return verified > 0;
    }

    /// <summary>
    /// 扫描室外场景中已加载的庭院物体，只保留落在当前地块范围内的。
    /// 不依赖庭院背包，可用于保存他人庭院；邮箱等可交互物件不在此列表中。
    /// </summary>
    private unsafe void LoadExteriorFromWorldObjects(HousingObjectManager* mgr, Quaternion rotateVector)
    {
        // 地块半宽，按各住宅区最大的地块目测取值（来自 DisPlace）。
        var (xMax, zMax) = PlotLocation.size switch
        {
            "l" => (20.5f, 24.5f),
            "m" => (16.5f, 16.5f),
            "s" => (12.5f, 12.5f),
            _ => (0f, 0f),
        };
        const float yMax = 7f;

        for (var i = 0; i < 600; i++)
        {
            var oPtr = mgr->Objects[i];
            if (oPtr == 0) continue;

            var gameObj = (HousingGameObject*)oPtr;

            if (!Svc.Data.GetExcelSheet<HousingYardObject>().TryGetRow(gameObj->housingRowId, out var yardObject)) continue;
            if (!yardObject.Item.IsValid || yardObject.Item.RowId == 0) continue;

            var location = new Vector3(gameObj->X, gameObj->Y, gameObj->Z);
            var newLocation = Vector3.Transform(location - PlotLocation.ToVector(), rotateVector);

            if (Math.Abs(newLocation.X) > xMax || Math.Abs(newLocation.Y) > yMax || Math.Abs(newLocation.Z) > zMax)
                continue;

            var housingItem = new HousingItem(
                yardObject.Item.Value,
                gameObj->color,
                newLocation.X,
                newLocation.Y,
                newLocation.Z,
                gameObj->rotation + PlotLocation.rotation
            );
            housingItem.ItemStruct = (IntPtr)gameObj->Item;

            ExteriorItemList.Add(housingItem);
        }

        Svc.Log.Debug($"通过场景扫描读取到 {ExteriorItemList.Count} 件庭院家具");
    }

    public bool IsSelectedFloor(float y)
    {
        if (Memory.Instance.GetCurrentTerritory() != Memory.HousingArea.Indoors || Memory.Instance.GetIndoorHouseSize().Equals("Apartment")) return true;

        if (y < -0.001) return Config.Basement;
        if (y >= -0.001 && y < 6.999) return Config.GroundFloor;

        if (y >= 6.999)
        {
            if (Memory.Instance.HasUpperFloor()) return Config.UpperFloor;
            else return Config.GroundFloor;
        }

        return false;
    }


    public unsafe void LoadInterior()
    {
        SaveLayoutManager.LoadInteriorFixtures();

        List<HousingGameObject> dObjects;
        Memory.Instance.TryGetNameSortedHousingGameObjectList(out dObjects);

        InteriorItemList.Clear();

        foreach (var gameObject in dObjects)
        {
            uint furnitureKey = gameObject.housingRowId;

            if (!Svc.Data.GetExcelSheet<HousingFurniture>().TryGetRow(furnitureKey, out var furniture)) continue;

            if (!furniture.Item.IsValid) continue;

            Item item = furniture.Item.Value;

            if (item.RowId == 0) continue;

            if (!IsSelectedFloor(gameObject.Y)) continue;

            var housingItem = new HousingItem(item, gameObject);
            housingItem.ItemStruct = (IntPtr)gameObject.Item;

            if (gameObject.Item != null && gameObject.Item->MaterialManager != null)
            {
                ushort material = gameObject.Item->MaterialManager->MaterialSlot1;
                housingItem.MaterialItemKey = HousingData.Instance.GetMaterialItemKey(item.RowId, material);
                housingItem.IsMaterial = true;
            }

            InteriorItemList.Add(housingItem);
        }

        Config.Save();

    }


    public unsafe void LoadIsland()
    {
        SaveLayoutManager.LoadIslandFixtures();

        List<HousingGameObject> objects;
        Memory.Instance.TryGetIslandGameObjectList(out objects);
        ExteriorItemList.Clear();

        foreach (var gameObject in objects)
        {
            uint furnitureKey = gameObject.housingRowId;

            if (!Svc.Data.GetExcelSheet<HousingFurniture>().TryGetRow(furnitureKey, out var furniture)) continue;
            if (!furniture.Item.IsValid) continue;

            Item item = furniture.Item.Value;

            if (item.RowId == 0) continue;

            var housingItem = new HousingItem(item, gameObject);
            housingItem.ItemStruct = (IntPtr)gameObject.Item;

            ExteriorItemList.Add(housingItem);
        }

        Config.Save();
    }

    public void GetGameLayout()
    {

        Memory Mem = Memory.Instance;
        var currentTerritory = Mem.GetCurrentTerritory();

        var itemList = currentTerritory == HousingArea.Indoors ? InteriorItemList : ExteriorItemList;
        itemList.Clear();

        switch (currentTerritory)
        {
            case HousingArea.Outdoors:
                LoadExterior();
                break;

            case HousingArea.Indoors:
                LoadInterior();
                break;

            case HousingArea.Island:
                LoadIsland();
                break;
        }

        Svc.Log.Debug(String.Format("Loaded {0} furniture items", itemList.Count));

        Config.HiddenScreenItemHistory = new List<int>();
        Config.Save();
    }

    private void TerritoryChanged(uint territory)
    {
        Config.DrawScreen = false;
        Config.Save();
    }

    public unsafe void CommandHandler(string command, string arguments)
    {
        var args = arguments.Trim().Replace("\"", string.Empty);

        try
        {
            if (string.IsNullOrEmpty(args) || args.Equals("config", StringComparison.OrdinalIgnoreCase))
            {
                Gui.ConfigWindow.IsOpen = !Gui.ConfigWindow.IsOpen;
            }
        }
        catch (Exception e)
        {
            LogError(e.Message, e.StackTrace);
        }
    }

    public static void Log(string message, string? detail_message = null)
    {
        var msg = $"{message}";
        Svc.Log.Info(string.IsNullOrEmpty(detail_message) ? msg : detail_message);
        Svc.Chat.Print(msg);
    }

    public static void LogError(string message, string? detail_message = null)
    {
        var msg = $"{message}";
        Svc.Log.Error(msg);

        if (!string.IsNullOrEmpty(detail_message))
            Svc.Log.Error(detail_message);

        Svc.Chat.PrintError(msg);
    }

}

