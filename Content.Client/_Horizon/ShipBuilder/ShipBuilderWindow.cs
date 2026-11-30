using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.ShipBuilder;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using static Robust.Client.UserInterface.Controls.BaseButton;

namespace Content.Client._Horizon.ShipBuilder;

/// <summary>
/// Окно консоли верфи. Слева меню в стиле меню спавна (поиск, список с иконками, «Стереть», поворот),
/// справа камера чертёжной карты.
/// </summary>
public sealed class ShipBuilderWindow : DefaultWindow
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly ITileDefinitionManager _tiles = default!;
    [Dependency] private readonly IResourceCache _resources = default!;

    private readonly ShipBuilderView _view;

    // Меню.
    private readonly Button _entitiesTab = new() { Text = Loc.GetString("ship-builder-tool-entity"), ToggleMode = true, HorizontalExpand = true, StyleClasses = { "OpenRight" } };
    private readonly Button _tilesTab = new() { Text = Loc.GetString("ship-builder-tool-tile"), ToggleMode = true, HorizontalExpand = true, StyleClasses = { "OpenLeft" } };
    private readonly LineEdit _search = new() { HorizontalExpand = true, PlaceHolder = Loc.GetString("ship-builder-search") };
    private readonly Button _clearButton = new() { Text = Loc.GetString("ship-builder-clear"), Disabled = true };
    private readonly ScrollContainer _entityScroll = new() { MinSize = new Vector2(200, 0), VerticalExpand = true };
    private readonly PrototypeListContainer _entityList = new();
    private readonly ItemList _tileList = new() { VerticalExpand = true, Visible = false };
    private readonly EntitySpawnButton _measure = new();
    private readonly Button _eraseButton = new() { Text = Loc.GetString("ship-builder-tool-erase"), ToggleMode = true };
    private readonly Button _rotateButton = new() { Text = Loc.GetString("ship-builder-rotate"), HorizontalExpand = true };
    private readonly Label _rotationLabel = new();
    private readonly Label _stats = new();
    private readonly Label _server = new();

    // Данные.
    private readonly List<EntityPrototype> _allEntities = new();
    private readonly List<EntityPrototype> _shownEntities = new();
    private readonly List<ITileDefinition> _allTiles = new();
    private readonly List<ITileDefinition> _shownTiles = new();
    private List<string> _knownTiles = new();
    private List<string> _knownEntities = new();
    private (int start, int end) _lastIndices = (0, -1);
    private EntitySpawnButton? _selectedButton;
    private bool _clearingTileSelection;

    private ShipBuilderTool _tool = ShipBuilderTool.Tile;
    private string _id = string.Empty;
    private int _rotation;

    public event Action<Vector2, ShipBuilderTool, string, int>? OnPlace;
    public event Action<Vector2>? OnMoveCamera;

    public ShipBuilderWindow()
    {
        IoCManager.InjectDependencies(this);

        Title = Loc.GetString("ship-builder-title");
        MinSize = new Vector2(840, 560);

        var root = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal };
        Contents.AddChild(root);

        var side = new BoxContainer
        {
            Orientation = BoxContainer.LayoutOrientation.Vertical,
            SetWidth = 300,
            Margin = new Thickness(0, 0, 6, 0),
        };
        root.AddChild(side);

        // Переключатель «Детали / Тайлы».
        var tabs = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal };
        tabs.AddChild(_entitiesTab);
        tabs.AddChild(_tilesTab);
        side.AddChild(tabs);

        // Поиск и «Очистить», как в меню спавна.
        var searchRow = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal };
        searchRow.AddChild(_search);
        searchRow.AddChild(_clearButton);
        side.AddChild(searchRow);

        _entityScroll.AddChild(_entityList);
        side.AddChild(_entityScroll);
        side.AddChild(_tileList);

        // Для расчёта высоты кнопки виртуализированного списка.
        _measure.Measure(Vector2Helpers.Infinity);

        var bottom = new BoxContainer { Orientation = BoxContainer.LayoutOrientation.Horizontal };
        bottom.AddChild(_eraseButton);
        bottom.AddChild(_rotateButton);
        side.AddChild(bottom);
        side.AddChild(_rotationLabel);
        side.AddChild(_stats);
        side.AddChild(_server);
        foreach (var line in Loc.GetString("ship-builder-hint").Split('|'))
        {
            side.AddChild(new Label { Text = line, FontColorOverride = Color.Gray });
        }

        _view = new ShipBuilderView();
        root.AddChild(_view);

        _entitiesTab.OnPressed += _ => SetTab(false);
        _tilesTab.OnPressed += _ => SetTab(true);
        _search.OnTextChanged += args =>
        {
            _clearButton.Disabled = string.IsNullOrEmpty(args.Text);
            BuildEntityList();
            BuildTileList();
        };
        _clearButton.OnPressed += _ =>
        {
            _search.Clear();
            _clearButton.Disabled = true;
            BuildEntityList();
            BuildTileList();
        };
        _entityScroll.OnScrolled += UpdateVisibleEntities;
        OnResized += UpdateVisibleEntities;
        _tileList.OnItemSelected += OnTileSelected;
        _eraseButton.OnToggled += OnEraseToggled;
        _rotateButton.OnPressed += _ =>
        {
            _rotation = (_rotation + 90) % 360;
            UpdateRotation();
        };

        _view.OnPaint += world =>
        {
            // Без выбранного элемента кликать нечем.
            if (_tool != ShipBuilderTool.Erase && string.IsNullOrEmpty(_id))
                return;

            OnPlace?.Invoke(world, _tool, _id, _rotation);
        };
        _view.OnPan += delta => OnMoveCamera?.Invoke(delta);

        SetTab(false);
        UpdateRotation();
    }

    protected override void Opened()
    {
        base.Opened();
        _search.GrabKeyboardFocus();
    }

    private void SetTab(bool tiles)
    {
        _entitiesTab.Pressed = !tiles;
        _tilesTab.Pressed = tiles;
        _entityScroll.Visible = !tiles;
        _tileList.Visible = tiles;

        // Размеры списка меняются, пересчитываем видимые кнопки.
        _lastIndices = (0, -1);
        _entityList.RemoveAllChildren();
        _selectedButton = null;
        UpdateVisibleEntities();
    }

    private void UpdateRotation()
    {
        _rotationLabel.Text = Loc.GetString("ship-builder-rotation", ("degrees", _rotation));
    }

    #region Выбор

    private void ClearSelectedButton()
    {
        if (_selectedButton != null)
            _selectedButton.ActualButton.Pressed = false;

        _selectedButton = null;
    }

    private void ClearTileSelection()
    {
        _clearingTileSelection = true;
        _tileList.ClearSelected();
        _clearingTileSelection = false;
    }

    private void OnEraseToggled(ButtonToggledEventArgs args)
    {
        if (args.Pressed)
        {
            ClearSelectedButton();
            ClearTileSelection();
            _tool = ShipBuilderTool.Erase;
            _id = string.Empty;
        }
        else if (_tool == ShipBuilderTool.Erase)
        {
            _tool = ShipBuilderTool.Entity;
            _id = string.Empty;
        }
    }

    private void OnTileSelected(ItemList.ItemListSelectedEventArgs args)
    {
        if (_clearingTileSelection)
            return;

        ClearSelectedButton();
        _eraseButton.Pressed = false;
        _tool = ShipBuilderTool.Tile;
        _id = _shownTiles[args.ItemIndex].ID;
    }

    private void OnEntityButtonToggled(ButtonToggledEventArgs args)
    {
        var item = (EntitySpawnButton) args.Button.Parent!;

        // Повторное нажатие снимает выбор.
        if (_selectedButton == item)
        {
            _selectedButton = null;
            if (_tool == ShipBuilderTool.Entity)
                _id = string.Empty;
            return;
        }

        ClearSelectedButton();
        ClearTileSelection();
        _eraseButton.Pressed = false;

        _selectedButton = item;
        _tool = ShipBuilderTool.Entity;
        _id = item.PrototypeID;
    }

    #endregion

    #region Список деталей (виртуализация как в меню спавна)

    private void BuildEntityList()
    {
        var search = _search.Text;

        _shownEntities.Clear();
        _entityList.RemoveAllChildren();
        _lastIndices = (0, -1);
        _selectedButton = null;

        foreach (var prototype in _allEntities)
        {
            if (DoesEntityMatchSearch(prototype, search))
                _shownEntities.Add(prototype);
        }

        _shownEntities.Sort((a, b) =>
        {
            var names = string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
            return names != 0 ? names : string.Compare(a.ID, b.ID, StringComparison.Ordinal);
        });

        _entityList.TotalItemCount = _shownEntities.Count;
        _entityScroll.SetScrollValue(new Vector2(0, 0));
        UpdateVisibleEntities();
    }

    private static bool DoesEntityMatchSearch(EntityPrototype prototype, string search)
    {
        if (string.IsNullOrWhiteSpace(search))
            return true;

        search = search.Trim();
        return prototype.ID.Contains(search, StringComparison.InvariantCultureIgnoreCase)
               || (!string.IsNullOrEmpty(prototype.Name)
                   && prototype.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase));
    }

    private void UpdateVisibleEntities()
    {
        if (!_entityScroll.Visible || _entityList.Parent == null)
            return;

        var height = _measure.DesiredSize.Y + PrototypeListContainer.Separation;
        if (height <= 0)
            return;

        var offset = Math.Max(-_entityList.Position.Y, 0);
        var startIndex = (int) Math.Floor(offset / height);
        _entityList.ItemOffset = startIndex;

        var (prevStart, prevEnd) = _lastIndices;

        var endIndex = startIndex - 1;
        var spaceUsed = -height;
        while (spaceUsed < _entityList.Parent.Height)
        {
            spaceUsed += height;
            endIndex += 1;
        }

        endIndex = Math.Min(endIndex, _shownEntities.Count - 1);

        if (endIndex == prevEnd && startIndex == prevStart)
            return;

        _lastIndices = (startIndex, endIndex);

        // Убираем кнопки, ушедшие за верхний край.
        for (var i = prevStart; i < startIndex && i <= prevEnd; i++)
        {
            _entityList.RemoveChild(_entityList.GetChild(0));
        }

        // Убираем кнопки, ушедшие за нижний край.
        for (var i = prevEnd; i > endIndex && i >= prevStart; i--)
        {
            _entityList.RemoveChild(_entityList.GetChild(_entityList.ChildCount - 1));
        }

        // Добавляем появившиеся сверху.
        for (var i = Math.Min(prevStart - 1, endIndex); i >= startIndex; i--)
        {
            InsertEntityButton(_shownEntities[i], true, i);
        }

        // Добавляем появившиеся снизу.
        for (var i = Math.Max(prevEnd + 1, startIndex); i <= endIndex; i++)
        {
            InsertEntityButton(_shownEntities[i], false, i);
        }
    }

    private void InsertEntityButton(EntityPrototype prototype, bool insertFirst, int index)
    {
        var button = new EntitySpawnButton
        {
            Prototype = prototype,
            Index = index,
        };

        var text = string.IsNullOrEmpty(prototype.Name) ? prototype.ID : prototype.Name;
        if (!string.IsNullOrWhiteSpace(prototype.EditorSuffix))
            text += $" [{prototype.EditorSuffix}]";

        button.EntityLabel.Text = text;
        button.ActualButton.ToolTip = prototype.Description;
        button.EntityTextureRects.SetPrototype(prototype.ID);

        if (_tool == ShipBuilderTool.Entity && prototype.ID == _id)
        {
            _selectedButton = button;
            button.ActualButton.Pressed = true;
        }

        button.ActualButton.OnToggled += OnEntityButtonToggled;

        _entityList.AddChild(button);
        if (insertFirst)
            button.SetPositionInParent(0);
    }

    #endregion

    #region Список тайлов

    private void BuildTileList()
    {
        var search = _search.Text?.Trim() ?? string.Empty;

        _shownTiles.Clear();
        _clearingTileSelection = true;
        _tileList.Clear();
        _clearingTileSelection = false;

        foreach (var def in _allTiles)
        {
            if (search.Length == 0
                || Loc.GetString(def.Name).Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || def.ID.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                _shownTiles.Add(def);
            }
        }

        _shownTiles.Sort((a, b) => string.Compare(Loc.GetString(a.Name), Loc.GetString(b.Name), StringComparison.CurrentCulture));

        foreach (var def in _shownTiles)
        {
            Texture? texture = null;
            var path = def.Sprite?.ToString();
            if (path != null)
                texture = _resources.GetResource<TextureResource>(path);

            var item = _tileList.AddItem(Loc.GetString(def.Name), texture);

            // Сохраняем выбор при пересборке.
            if (_tool == ShipBuilderTool.Tile && def.ID == _id)
            {
                _clearingTileSelection = true;
                item.Selected = true;
                _clearingTileSelection = false;
            }
        }
    }

    #endregion

    public void UpdateState(ShipBuilderBuiState state)
    {
        if (!_knownTiles.SequenceEqual(state.TileIds))
        {
            _knownTiles = new List<string>(state.TileIds);
            _allTiles.Clear();
            foreach (var id in _knownTiles)
            {
                _allTiles.Add(_tiles[id]);
            }

            BuildTileList();
        }

        if (!_knownEntities.SequenceEqual(state.EntityIds))
        {
            _knownEntities = new List<string>(state.EntityIds);
            _allEntities.Clear();
            foreach (var id in _knownEntities)
            {
                if (_proto.TryIndex<EntityPrototype>(id, out var prototype))
                    _allEntities.Add(prototype);
            }

            BuildEntityList();
        }

        // Если ничего не выбрано - берём первый тайл, чтобы можно было сразу строить.
        if (string.IsNullOrEmpty(_id) && _tool != ShipBuilderTool.Erase && _shownTiles.Count > 0)
        {
            _tool = ShipBuilderTool.Tile;
            _id = _shownTiles[0].ID;
            _clearingTileSelection = true;
            _tileList[0].Selected = true;
            _clearingTileSelection = false;
        }

        _stats.Text = Loc.GetString("ship-builder-stats", ("tiles", state.Tiles), ("objects", state.Objects));
        _server.Text = Loc.GetString(state.ServerLinked ? "ship-builder-server-linked" : "ship-builder-server-missing");
        _view.SetCamera(state.Camera);
    }

    public override void Close()
    {
        _view.Release();
        base.Close();
    }
}
