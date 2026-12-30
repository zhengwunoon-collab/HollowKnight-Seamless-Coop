using System.Collections.Generic;
using Hkmp.Api.Client;
using Hkmp.Game.Settings;
using Hkmp.Game.Client.Entity;
using Hkmp.Networking.Client;
using Hkmp.Util;
using Modding;
using UnityEngine;
using Logger = Hkmp.Logging.Logger;
using Vector2 = Hkmp.Math.Vector2;

namespace Hkmp.Game.Client;

/// <summary>
/// A class that manages player locations on the in-game map.
/// </summary>
internal class MapManager : IMapManager {
    /// <summary>
    /// The net client instance.
    /// </summary>
    private readonly NetClient _netClient;

    /// <summary>
    /// The current server settings.
    /// </summary>
    private readonly ServerSettings _serverSettings;

    /// <summary>
    /// Dictionary containing map icon objects per player ID.
    /// </summary>
    private readonly Dictionary<ushort, PlayerMapEntry> _mapEntries;

    /// <summary>
    /// The last sent map position.
    /// </summary>
    private Vector3 _lastPosition;

    /// <summary>
    /// The value of the last sent whether the map icon was active. If true, we have sent to the server
    /// that we have a map icon active. Otherwise, we have sent to the server that we don't have a map
    /// icon active.
    /// </summary>
    private bool _lastSentMapIcon;

    /// <summary>
    /// Whether we should display the map icons. True if the map is opened, false otherwise.
    /// </summary>
    private bool _displayingIcons;
    private float _refreshMap;
    private readonly List<Rect> _labelBounds = new();

    public MapManager(NetClient netClient, ServerSettings serverSettings) {
        _netClient = netClient;
        _serverSettings = serverSettings;

        _mapEntries = new Dictionary<ushort, PlayerMapEntry>();
    }

    /// <summary>
    /// Initialize the map manager.
    /// </summary>
    public void Initialize() {
        // Register the disconnect event so we can remove map icons
        _netClient.DisconnectEvent += OnDisconnect;
    }

    /// <summary>
    /// Register the hooks needed for map related operations.
    /// </summary>
    public void RegisterHooks() {
        // Register a hero controller update callback, so we can update the map icon position
        On.HeroController.Update += HeroControllerOnUpdate;

        // Register when the player closes their map, so we can hide the icons
        On.GameMap.CloseQuickMap += OnCloseQuickMap;

        // Register when the player opens their map, which is when the compass position is calculated 
        On.GameMap.PositionCompass += OnPositionCompass;
        On.GameMap.SetupMapMarkers += OnSetupMarkers;
        On.GameMap.DisableMarkers += OnDisableMarkers;
    }

    /// <summary>
    /// Deregister the hooks needed for map related operations.
    /// </summary>
    public void DeregisterHooks() {
        On.HeroController.Update -= HeroControllerOnUpdate;

        On.GameMap.CloseQuickMap -= OnCloseQuickMap;

        On.GameMap.PositionCompass -= OnPositionCompass;
        On.GameMap.SetupMapMarkers -= OnSetupMarkers;
        On.GameMap.DisableMarkers -= OnDisableMarkers;
    }

    /// <summary>
    /// Callback method for the HeroController#Update method.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The HeroController instance.</param>
    private void HeroControllerOnUpdate(On.HeroController.orig_Update orig, HeroController self) {
        // Execute the original method
        orig(self);
        if (!PlayableHero.Body) PublishLocation();
    }

    internal void PublishLocation() {

        // If we are not connect, we don't have to send anything
        if (!_netClient.IsConnected) {
            return;
        }

        // Check whether the player has a map location for an icon
        if (_displayingIcons && Time.unscaledTime >= _refreshMap) {
            _refreshMap = Time.unscaledTime + .25f;
            UpdateMapIconsActive();
        }
        var broadcast = _serverSettings.AlwaysShowMapIcons ||
            _serverSettings.OnlyBroadcastMapIconWithWaywardCompass &&
            PlayerData.instance.GetBool(nameof(PlayerData.equippedCharm_2));
        var newPosition = Vector3.zero;
        var hasMapIcon = broadcast && TryGetMapLocation(out newPosition);

        if (hasMapIcon != _lastSentMapIcon) {
            _lastSentMapIcon = hasMapIcon;

            _netClient.UpdateManager.UpdatePlayerMapIcon(hasMapIcon);

            // If we don't have a map icon anymore, we reset the last position so that
            // if we have an icon again, we will immediately also send a map position update
            if (!hasMapIcon) {
                _lastPosition = Vector3.zero;
            }
        }

        // If we don't currently have a map icon active or if we are in a scene transition,
        // we don't send map position updates
        if (!hasMapIcon || global::GameManager._instance.IsInSceneTransition) {
            return;
        }

        // Only send update if the position changed
        if (newPosition != _lastPosition) {
            var vec2 = new Vector2(newPosition.x, newPosition.y);

            _netClient.UpdateManager.UpdatePlayerMapPosition(vec2);

            // Update the last position, since it changed
            _lastPosition = newPosition;
        }
    }

    /// <summary>
    /// Try to get the current map location of the local player.
    /// </summary>
    /// <param name="mapLocation">A Vector3 representing the map location or the zero vector if the map location could not be found.</param>
    /// <returns>true if the map location could be found; false otherwise.</returns>
    private bool TryGetMapLocation(out Vector3 mapLocation) {
        // Set the default value for the map location
        mapLocation = Vector3.zero;

        // Get the game manager instance
        var gameManager = global::GameManager.instance;
        // Get the current map zone of the game manager and check whether we are in
        // an area that doesn't shop up on the map
        var currentMapZone = gameManager.GetCurrentMapZone();

        // Get the game map instance
        var gameMap = GetGameMap();
        if (!gameMap || !PlayerData.instance.hasMap || currentMapZone is "DREAM_WORLD" or "WHITE_PALACE" or "GODS_GLORY") {
            return false;
        }

        // This is what the PositionCompass method in GameMap calculates to determine
        // the compass icon location
        // We mimic it, because we need it to always update instead of only when the map is open
        string sceneName;
        if (gameMap.inRoom) {
            currentMapZone = gameMap.doorMapZone;
            sceneName = gameMap.doorScene;
        } else {
            sceneName = gameManager.sceneName;
        }

        GameObject sceneObject = null;
        var areaObject = GetAreaObjectByName(gameMap, currentMapZone);

        if (!areaObject || !Owns(gameMap, areaObject)) {
            return false;
        }

        for (var i = 0; i < areaObject.transform.childCount; i++) {
            var childObject = areaObject.transform.GetChild(i).gameObject;
            if (childObject.name.Equals(sceneName)) {
                sceneObject = childObject;
                break;
            }
        }

        if (sceneObject == null) {
            return false;
        }

        var sceneObjectPos = sceneObject.transform.localPosition;
        var areaObjectPos = areaObject.transform.localPosition;

        var currentScenePos = new Vector3(
            sceneObjectPos.x + areaObjectPos.x,
            sceneObjectPos.y + areaObjectPos.y,
            0f
        );

        var spriteRenderer = sceneObject.GetComponent<SpriteRenderer>();
        if (!spriteRenderer || !spriteRenderer.sprite) {
            return false;
        }

        var size = spriteRenderer.sprite.bounds.size;

        Vector3 position;

        if (gameMap.inRoom) {
            if (gameMap.doorSceneWidth <= 0 || gameMap.doorSceneHeight <= 0) {
                if (!gameManager.IsInSceneTransition) _netClient.UpdateManager.InvalidCompass("map-door");
                return false;
            }
            position = new Vector3(
                currentScenePos.x - size.x / 2.0f + (gameMap.doorX + gameMap.doorOriginOffsetX) /
                gameMap.doorSceneWidth *
                size.x,
                currentScenePos.y - size.y / 2.0f + (gameMap.doorY + gameMap.doorOriginOffsetY) /
                gameMap.doorSceneHeight *
                size.y,
                -1f
            );
        } else {
            var body = PlayableHero.Body;
            var playerPosition = body ? body.transform.position : HeroController.instance.transform.position;

            var originOffsetX = ReflectionHelper.GetField<GameMap, float>(gameMap, "originOffsetX");
            var originOffsetY = ReflectionHelper.GetField<GameMap, float>(gameMap, "originOffsetY");
            var sceneWidth = ReflectionHelper.GetField<GameMap, float>(gameMap, "sceneWidth");
            var sceneHeight = ReflectionHelper.GetField<GameMap, float>(gameMap, "sceneHeight");
            if (sceneWidth <= 0 || sceneHeight <= 0) {
                if (!gameManager.IsInSceneTransition) _netClient.UpdateManager.InvalidCompass("map-room");
                return false;
            }

            position = new Vector3(
                currentScenePos.x - size.x / 2.0f + (playerPosition.x + originOffsetX) / sceneWidth *
                size.x,
                currentScenePos.y - size.y / 2.0f + (playerPosition.y + originOffsetY) / sceneHeight *
                size.y,
                -1f
            );
        }

        // Hide the previous marker as well as skipping this sample. Otherwise
        // invalid offsets can leave a valid icon stranded in the last room.
        if (!float.IsFinite(position.x) || !float.IsFinite(position.y)) {
            if (!gameManager.IsInSceneTransition) _netClient.UpdateManager.InvalidCompass("map-invalid");
            return false;
        }
        mapLocation = position;
        return true;
    }

    /// <summary>
    /// Update whether the given player has an active map icon.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="hasMapIcon">Whether the player has an active map icon.</param>
    public void UpdatePlayerHasIcon(ushort id, bool hasMapIcon) {
        // If there does not exist an entry for this ID yet, we create it
        if (!_mapEntries.TryGetValue(id, out var mapEntry)) {
            _mapEntries[id] = mapEntry = new PlayerMapEntry();
        }

        if (mapEntry.HasMapIcon) {
            if (!hasMapIcon) {
                // If the player had an active map icon, but we receive that they do not anymore
                // we destroy the map icon object if it exists
                if (mapEntry.GameObject != null) {
                    Object.Destroy(mapEntry.GameObject);
                }
            }
        } else {
            if (hasMapIcon) {
                // If the player did not have an active map icon, but we receive that they do we
                // create an icon
                CreatePlayerIcon(id, mapEntry.Position);
            }
        }

        mapEntry.HasMapIcon = hasMapIcon;
        if (hasMapIcon && _displayingIcons) RefreshIcon(id, mapEntry);
    }

    /// <summary>
    /// Update the map icon of a given player with the given position.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="position">The new position on the map.</param>
    public void UpdatePlayerIcon(ushort id, Vector2 position) {
        // If there does not exist an entry for this id yet, we create it
        if (!_mapEntries.TryGetValue(id, out var mapEntry)) {
            _mapEntries[id] = mapEntry = new PlayerMapEntry();
        }

        // Always store the position in case we later get an active map icon without position
        mapEntry.Position = position;

        // If the player does not have an active map icon
        if (!mapEntry.HasMapIcon) {
            return;
        }

        // Check whether the object still exists
        var mapObject = mapEntry.GameObject;
        if (mapObject == null) {
            CreatePlayerIcon(id, position);
            return;
        }

        // Check if the transform is still valid and otherwise destroy the object
        // This is possible since whenever we receive a new update packet, we
        // will just create a new map icon
        var transform = mapObject.transform;
        if (transform == null) {
            Object.Destroy(mapObject);
            return;
        }

        var unityPosition = new Vector3(
            position.X,
            position.Y,
            transform.localPosition.z
        );

        // Update the position of the player icon
        transform.localPosition = unityPosition;
        if (_displayingIcons) RefreshIcon(id, mapEntry);
    }

    /// <summary>
    /// Callback method on the GameMap#CloseQuickMap method.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The GameMap instance.</param>
    private void OnCloseQuickMap(On.GameMap.orig_CloseQuickMap orig, GameMap self) {
        orig(self);

        // We have closed the map, so we can disable the icons
        _displayingIcons = false;
        ObservationClient.Instance?.Partners.ClosePins();
        UpdateMapIconsActive();
    }

    /// <summary>
    /// Callback method on the GameMap#PositionCompass method.
    /// </summary>
    /// <param name="orig">The original method.</param>
    /// <param name="self">The GameMap instance.</param>
    /// <param name="posShade">The boolean value whether to position the shade.</param>
    private void OnPositionCompass(On.GameMap.orig_PositionCompass orig, GameMap self, bool posShade) {
        orig(self, posShade);

        var posGate = ReflectionHelper.GetField<GameMap, bool>(self, "posGate");

        // If this is a call where we either update the shade position or the dream gate position,
        // we don't want to display the icons again, because we haven't opened the map
        if (posShade || posGate) {
            return;
        }

        // Otherwise, we have opened the map
        _displayingIcons = true;
        ObservationClient.Instance?.Partners.OpenPins(self);
        UpdateMapIconsActive();
    }

    // HKMultiplayerMOD PartnerMap and SharedMapMarkers (f982e76b, MIT).
    private void OnSetupMarkers(On.GameMap.orig_SetupMapMarkers orig, GameMap map) {
        orig(map);
        ObservationClient.Instance?.Partners.OpenPins(map);
        UpdateMapIconsActive();
    }

    private void OnDisableMarkers(On.GameMap.orig_DisableMarkers orig, GameMap map) {
        orig(map);
        ObservationClient.Instance?.Partners.ClosePins();
    }

    private static bool Owns(GameMap map, GameObject area) {
        var pd = PlayerData.instance;
        if (area == map.areaAncientBasin) return pd.mapAbyss;
        if (area == map.areaCity) return pd.mapCity;
        if (area == map.areaCliffs) return pd.mapCliffs;
        if (area == map.areaCrossroads) return pd.mapCrossroads;
        if (area == map.areaCrystalPeak) return pd.mapMines;
        if (area == map.areaDeepnest) return pd.mapDeepnest;
        if (area == map.areaFogCanyon) return pd.mapFogCanyon;
        if (area == map.areaFungalWastes) return pd.mapFungalWastes;
        if (area == map.areaGreenpath) return pd.mapGreenpath;
        if (area == map.areaKingdomsEdge) return pd.mapOutskirts;
        if (area == map.areaQueensGardens) return pd.mapRoyalGardens;
        if (area == map.areaRestingGrounds) return pd.mapRestingGrounds;
        if (area == map.areaDirtmouth) return pd.mapDirtmouth;
        if (area == map.areaWaterways) return pd.mapWaterways;
        return false;
    }

    private static GameObject[] Areas(GameMap map) => new[] {
        map.areaAncientBasin, map.areaCity, map.areaCliffs, map.areaCrossroads, map.areaCrystalPeak, map.areaDeepnest,
        map.areaFogCanyon, map.areaFungalWastes, map.areaGreenpath, map.areaKingdomsEdge, map.areaQueensGardens,
        map.areaRestingGrounds, map.areaDirtmouth, map.areaWaterways
    };

    // Temporary signals can point into an unknown room. Read the authored
    // layout even on inactive areas, never call PositionCompass or open a map.
    internal static UnityEngine.Vector2 SignalBearing(ushort from, ushort to) {
        var gm = global::GameManager.instance;
        if (from == to || !gm || !gm.gameMap || !gm.gameMap.TryGetComponent<GameMap>(out var map) ||
            !EncodeUtil.TryGetStringName(from, out var here) || !EncodeUtil.TryGetStringName(to, out var there))
            return default;
        Transform a = null, b = null;
        foreach (var area in Areas(map)) {
            if (!area) continue;
            if (!a) a = area.transform.Find(here);
            if (!b) b = area.transform.Find(there);
            if (a && b) return ((UnityEngine.Vector2) (b.position - a.position)).normalized;
        }
        return default;
    }

    internal static bool Visible(GameMap map, Vector3 world, string scene = null) {
        if (!map || !PlayerData.instance.hasMap) return false;
        foreach (var area in Areas(map)) {
            if (!area || !area.activeInHierarchy || !Owns(map, area)) continue;
            foreach (Transform child in area.transform) {
                if (!child.gameObject.activeInHierarchy || !child.TryGetComponent<SpriteRenderer>(out var room) ||
                    !room.enabled || !room.sprite || room.color.a <= 0) continue;
                var box = room.bounds;
                world.z = box.center.z;
                if (!box.Contains(world)) continue;
                var name = child.name;
                if (scene != null && scene != name) continue;
                // Preprinted map shapes can overlap. Never reveal an unvisited room.
                var pd = PlayerData.instance;
                if (name == global::GameManager.instance.sceneName || pd.scenesMapped.Contains(name) ||
                    pd.scenesVisited.Contains(name)) return true;
            }
        }
        return false;
    }

    private void RefreshIcon(ushort id, PlayerMapEntry entry) {
        var icon = entry.GameObject;
        if (!icon) return;
        var view = ObservationClient.Instance;
        var player = view?.Partners.Player(id);
        var map = GetGameMap();
        var show = _displayingIcons && entry.HasMapIcon && player != null &&
            (_serverSettings.AlwaysShowMapIcons || PlayerData.instance.equippedCharm_2) &&
            view.Partners.Get(player) is { } entryData && entryData.Status is not (1 or 2) &&
            EncodeUtil.TryGetStringName(entryData.MapRoom, out var scene) &&
            Visible(map, icon.transform.position, scene);
        icon.SetActive(show);
        if (!show) return;
        if (!entry.LabelText) {
            var label = new GameObject("Partner name") { layer = icon.layer };
            label.transform.SetParent(icon.transform, false);
            entry.LabelText = Hkmp.Ui.Resources.FontManager.AddName(label, icon.GetComponentInChildren<Renderer>(), .075f);
            entry.LabelRenderer = label.GetComponent<MeshRenderer>();
            entry.Display = null;
        }
        var tint = view.Cloaks.Identity(id);
        if (entry.Tint == tint && entry.Display == player.Username) return;
        Tint(icon, tint);
        entry.Tint = tint;
        entry.Display = player.Username;
        entry.LabelText.text = player.Username;
        entry.LabelText.color = Color.Lerp(tint, Color.white, .35f);
    }

    private static void Tint(GameObject icon, Color color) {
        foreach (var renderer in icon.GetComponentsInChildren<SpriteRenderer>(true)) {
            renderer.color = color;
        }

        foreach (var sprite in icon.GetComponentsInChildren<tk2dBaseSprite>(true)) {
            sprite.color = color;
        }
    }

    private void UpdateMapIconsActive() {
        _labelBounds.Clear();
        foreach (var pair in _mapEntries) {
            var entry = pair.Value;
            RefreshIcon(pair.Key, entry);
            var label = entry.LabelText;
            if (!label || !label.gameObject.activeInHierarchy) continue;
            var bounds = entry.LabelRenderer.localBounds;
            var size = label.transform.TransformVector(bounds.size);
            if (size.x <= 0 || size.y <= 0) continue;
            var anchor = entry.GameObject.transform.position;
            var box = new Rect(anchor.x - size.x * .5f, anchor.y + size.y * 1.5f, size.x, size.y);
            // For a shared position leave the native exit arrow above the pair.
            // Mirror the second line below its own icon, then stack downwards.
            foreach (var other in _labelBounds) {
                if (!box.Overlaps(other)) continue;
                box.y = 2f * anchor.y - box.yMax;
                break;
            }
            var lift = PartnerTools.PlaceLabel(_labelBounds, box, .04f, true);
            var offset = label.transform.TransformVector(bounds.center);
            label.transform.position = new Vector3(anchor.x - offset.x, box.center.y + lift - offset.y,
                label.transform.position.z);
        }
    }

    /// <summary>
    /// Create a map icon for a player and store it in the mapping.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    /// <param name="position">The position of the map icon.</param>
    private void CreatePlayerIcon(ushort id, Vector2 position) {
        if (!_mapEntries.TryGetValue(id, out var mapEntry)) {
            return;
        }

        var gameMap = GetGameMap();
        if (gameMap == null) {
            return;
        }

        var compassIconPrefab = gameMap.compassIcon;
        if (compassIconPrefab == null) {
            Logger.Warn("CompassIcon prefab is null");
            return;
        }

        // Create a new player icon relative to the game map
        var mapIcon = Object.Instantiate(
            compassIconPrefab,
            gameMap.gameObject.transform
        );
        mapIcon.SetActive(false);

        var unityPosition = new Vector3(
            position.X,
            position.Y,
            compassIconPrefab.transform.localPosition.z
        );

        // Set the position of the player icon
        mapIcon.transform.localPosition = unityPosition;

        // Remove the bob effect when walking with the map
        Object.Destroy(mapIcon.LocateMyFSM("Mapwalk Bob"));

        // Put it in the list
        mapEntry.GameObject = mapIcon;
        if (_displayingIcons) RefreshIcon(id, mapEntry);
    }

    /// <summary>
    /// Remove a map entry for a player. For example, if they disconnect from the server.
    /// </summary>
    /// <param name="id">The ID of the player.</param>
    public void RemoveEntryForPlayer(ushort id) {
        if (_mapEntries.TryGetValue(id, out var mapEntry)) {
            if (mapEntry.GameObject != null) {
                Object.Destroy(mapEntry.GameObject);
            }

            _mapEntries.Remove(id);
        }
    }

    /// <summary>
    /// Remove all map icons.
    /// </summary>
    public void RemoveAllIcons() {
        // Destroy all existing map icons
        foreach (var mapEntry in _mapEntries.Values) {
            if (mapEntry.GameObject != null) {
                Object.Destroy(mapEntry.GameObject);
            }
        }
    }

    /// <summary>
    /// Callback method for when the local user disconnects.
    /// </summary>
    private void OnDisconnect() {
        RemoveAllIcons();

        _mapEntries.Clear();

        // Reset variables to their initial values
        _lastPosition = Vector3.zero;
        _lastSentMapIcon = false;
    }

    /// <summary>
    /// Get a valid instance of the GameMap class.
    /// </summary>
    /// <returns>An instance of GameMap.</returns>
    internal static GameMap GetGameMap() {
        var gameManager = global::GameManager.instance;
        if (gameManager == null) {
            return null;
        }

        var gameMapObject = gameManager.gameMap;
        if (gameMapObject == null) {
            return null;
        }

        var gameMap = gameMapObject.GetComponent<GameMap>();
        if (gameMap == null) {
            return null;
        }

        return gameMap;
    }

    /// <summary>
    /// Get an area object by its name.
    /// </summary>
    /// <param name="gameMap">The GameMap instance.</param>
    /// <param name="name">The name of the area to retrieve.</param>
    /// <returns>A GameObject representing the map area.</returns>
    private static GameObject GetAreaObjectByName(GameMap gameMap, string name) {
        switch (name) {
            case "ABYSS":
                return gameMap.areaAncientBasin;
            case "CITY":
            case "KINGS_STATION":
            case "SOUL_SOCIETY":
            case "LURIENS_TOWER":
                return gameMap.areaCity;
            case "CLIFFS":
                return gameMap.areaCliffs;
            case "CROSSROADS":
            case "SHAMAN_TEMPLE":
                return gameMap.areaCrossroads;
            case "MINES":
                return gameMap.areaCrystalPeak;
            case "DEEPNEST":
            case "BEASTS_DEN":
                return gameMap.areaDeepnest;
            case "FOG_CANYON":
            case "MONOMON_ARCHIVE":
                return gameMap.areaFogCanyon;
            case "WASTES":
            case "QUEENS_STATION":
                return gameMap.areaFungalWastes;
            case "GREEN_PATH":
                return gameMap.areaGreenpath;
            case "OUTSKIRTS":
            case "HIVE":
            case "COLOSSEUM":
                return gameMap.areaKingdomsEdge;
            case "ROYAL_GARDENS":
                return gameMap.areaQueensGardens;
            case "RESTING_GROUNDS":
                return gameMap.areaRestingGrounds;
            case "TOWN":
            case "KINGS_PASS":
                return gameMap.areaDirtmouth;
            case "WATERWAYS":
            case "GODSEEKER_WASTE":
                return gameMap.areaWaterways;
            default:
                return gameMap.gameObject.FindGameObjectInChildren(name);
        }
    }

    /// <inheritdoc />
    public bool TryGetEntry(ushort id, out IPlayerMapEntry playerMapEntry) {
        var found = _mapEntries.TryGetValue(id, out var entry);
        playerMapEntry = entry;

        return found;
    }

    /// <summary>
    /// An entry for an icon of a player.
    /// </summary>
    private class PlayerMapEntry : IPlayerMapEntry {
        /// <inheritdoc />
        internal TextMesh LabelText;
        internal MeshRenderer LabelRenderer;
        internal string Display;
        internal Color Tint;
        public bool HasMapIcon { get; set; }

        /// <inheritdoc />
        public Vector2 Position { get; set; } = Vector2.Zero;

        /// <summary>
        /// The game object corresponding to the map icon.
        /// </summary>
        public GameObject GameObject { get; set; }
    }
}
