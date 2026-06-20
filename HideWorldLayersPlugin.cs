namespace Eco.Mods.HideWorldLayers
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.ComponentModel;
    using System.Reflection;
    using Eco.Core.Controller;
    using Eco.Core.Plugins;
    using Eco.Core.Plugins.Interfaces;
    using Eco.Core.Systems;
    using Eco.Core.Utils;
    using Eco.Core.Utils.Threading;
    using Eco.Gameplay.Civics;
    using Eco.Gameplay.Components;
    using Eco.Gameplay.InfluenceObjects;
    using Eco.Gameplay.Items;
    using Eco.Gameplay.Minimap;
    using Eco.Gameplay.Objects;
    using Eco.Gameplay.Players;
    using Eco.Gameplay.Property;
    using Eco.Gameplay.Settlements;
    using Eco.Gameplay.UI.WorldMarker;
    using Eco.Shared.Gameplay;
    using Eco.Shared.Items;
    using Eco.Shared.Localization;
    using Eco.Shared.Networking;
    using Eco.Shared.Utils;
    using Eco.Simulation.WorldLayers;
    using Eco.Simulation.WorldLayers.Layers;

    public class HideWorldLayersMod : IModInit
    {
        public static ModRegistration Register() => new()
        {
            ModName         = "HideWorldLayers",
            ModDescription  = "Hides all World Layers, Property, Settlements, World Markers, Objects, and influence circles from the map.",
            ModDisplayName  = "Hide World Layers"
        };
    }

    [Priority(PriorityAttribute.Low)]
    public class HideWorldLayersPlugin : Singleton<HideWorldLayersPlugin>, IModKitPlugin, IInitializablePlugin
    {
        //Shared empty dictionary instance. Reusing the same reference prevents infinite PropertyChanged loops.
        static readonly Dictionary<int, MapEntry> EmptyEntries = new();

        //Cached references obtained via reflection once from DeltaControllerHashSet internals.
        Dictionary<MinimapObject, uint> minimapItems;
        object minimapItemsLock;

        //Reflection accessor for Deed.minimapObject (private field).
        FieldInfo deedMinimapField;

        //Periodic worker that removes minimap objects that were re-added between event-driven sweeps.
        IntervalActionWorker hideWorker;

        public void Initialize(TimedTask timer)
        {
            //--- World layers ---
            this.HideAllLayers();
            WorldLayerManager.Obj.OnInited.Add(this.HideAllLayers);
            // NOTE: Do NOT hook DiscoveryManager.NewItemsDiscoveredEvent here.
            // That event fires on every player skill level-up, which would call HideAllLayers()
            // dozens of times per hour. Each call fires Changed(VisibleLayers) for every layer —
            // generating ~50 network notifications per skill-up and drowning clients in traffic.
            // The periodic hideWorker below handles the one layer that fights back (Oilfield)
            // efficiently: at most one Changed(VisibleLayers) notification per second.

            //--- Property overlay ---
            PropertyManager.Obj.MapEntries = EmptyEntries;
            PropertyManager.Obj.PropertyChanged += this.OnPropertyChanged;

            //--- Settlement / town influence overlays and radius circles ---
            foreach (var type in SettlementType.All)
            {
                var map = InfluenceManager.Obj.GetMap(type);
                if (map == null) continue;
                this.ClearInfluenceMap(map);
                map.Influencers.Callbacks.OnChanged.Add(() => this.ClearInfluenceMap(map));
            }
            //Re-clear influence maps after every rebuild (the callback above only fires when the influencer list changes,
            //but the map data can be rebuilt with the same influencers when deeds change).
            SettlementManager.Obj.SettlementInfluenceChangedEvent.Add(_ => this.ClearAllInfluenceMaps());

            //--- World markers (global) ---
            foreach (var marker in CivicsData.Obj.GlobalMarkerList)
                marker.IsVisibleOnMinimap = false;
            CivicsData.Obj.GlobalMarkerList.Callbacks.OnAdd.Add(this.OnMarkerAdded);

            //--- World markers (per-user, existing + future logins) ---
            foreach (var user in UserManager.Users)
                this.HookUserMarkers(user);
            UserManager.OnUserLoggedIn.Add(this.HookUserMarkers);

            //--- World markers (settlement markers) ---
            foreach (var settlement in Registrars.Get<Settlement>())
                this.HookSettlementMarkers(settlement);
            Registrars.Get<Settlement>().Callbacks.OnAdd.Add((_, s) => this.HookSettlementMarkers((Settlement)s));

            //--- Minimap objects (world objects, deeds, settlements, players, trees) ---
            this.CacheMinimapItems();
            this.RemoveAllMinimapObjects();
            WorldObjectManager.WorldObjectAddedEvent.Add((_, _) => this.RemoveAllMinimapObjects());
            UserManager.OnUserLoggedIn.Add(_ => this.RemoveAllMinimapObjects());

            //--- Deed minimap objects (deeds re-add themselves when plots/ownership change via UpdateCenterPos) ---
            this.deedMinimapField = typeof(Deed).GetField("minimapObject", BindingFlags.NonPublic | BindingFlags.Instance);
            Registrars.Get<Deed>().Callbacks.OnAdd.Add((_, obj) => this.RemoveDeedMinimapObject((Deed)obj));

            //--- Periodic sweep: remove minimap objects AND re-hide any layer that became visible ---
            //The Oilfield layer has its own DiscoveryManager hook that re-enables itself each time
            //NewItemsDiscoveredEvent fires after OilDrillingSkill is discovered. HideVisibleLayers()
            //catches that within one second using at most one Changed(VisibleLayers) notification,
            //versus the ~50-per-skill-up flood the old DiscoveryManager hook caused.
            this.hideWorker = PeriodicWorkerFactory.CreateWithInterval(TimeSpan.FromSeconds(1), this.PeriodicHide);
            this.hideWorker.Start(ThreadPriorityTaskFactory.BelowNormal);
        }

        //Use reflection once to grab the private items dictionary and its lock from DeltaControllerHashSet.
        void CacheMinimapItems()
        {
            var hashSet = MinimapManager.Obj.DeltaHashSetObjects;
            var type    = hashSet.GetType();
            this.minimapItems     = (Dictionary<MinimapObject, uint>)type.GetField("items",    BindingFlags.NonPublic | BindingFlags.Instance).GetValue(hashSet);
            this.minimapItemsLock = type.GetField("dataLock", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(hashSet);
        }

        //Remove a specific deed's minimap object from the delta hash set so it never reaches the client.
        void RemoveDeedMinimapObject(Deed deed)
        {
            if (this.deedMinimapField?.GetValue(deed) is MinimapObject minimapObj)
                MinimapManager.Obj.DeltaHashSetObjects.Remove(minimapObj);
        }

        //Remove ALL minimap objects from the delta hash set. Uses a snapshot to avoid holding
        //the internal lock during Remove calls (which acquire the same lock).
        void RemoveAllMinimapObjects()
        {
            if (this.minimapItems == null) return;
            MinimapObject[] snapshot;
            lock (this.minimapItemsLock)
            {
                if (this.minimapItems.Count == 0) return;
                snapshot = new MinimapObject[this.minimapItems.Count];
                this.minimapItems.Keys.CopyTo(snapshot, 0);
            }
            foreach (var obj in snapshot)
                MinimapManager.Obj.DeltaHashSetObjects.Remove(obj);
        }

        //Clear both map entries (colors) and the map data (plot assignments) for an influence map.
        void ClearInfluenceMap(InfluenceMap map)
        {
            map.MapEntries = EmptyEntries;
            map.Map?.Fill(-1);
        }

        //Re-clear every influence map across all settlement types.
        void ClearAllInfluenceMaps()
        {
            foreach (var type in SettlementType.All)
            {
                var map = InfluenceManager.Obj.GetMap(type);
                if (map != null) this.ClearInfluenceMap(map);
            }
        }

        void OnMarkerAdded(INetObject _, object obj)
        {
            if (obj is WorldMarker marker)
                marker.IsVisibleOnMinimap = false;
        }

        void HookUserMarkers(User user)
        {
            this.SuppressUserMarkers(user);
            user.Markers.List.Callbacks.OnAdd.Add((_, obj) =>
            {
                if (obj is not WorldMarker marker) return;
                if (IsPlayerDroppedMarker(marker))                    user.Markers.Remove(marker);
                else if (this.HideSystemMarker(user.Markers, marker)) user.Markers.Changed(nameof(WorldMarkerManager.DisabledMarkers));
            });
        }

        //Delete player-dropped navigation markers and hide auto-generated ones (work orders, contracts) from
        //both minimap and world. Runs on hook and from the periodic worker, so a marker a player re-enables
        //via the markers panel gets suppressed again within a second.
        void SuppressUserMarkers(User user)
        {
            user.Markers.RemoveAll(IsPlayerDroppedMarker);
            var changed = false;
            foreach (var marker in user.Markers.List.ToList())
                changed |= this.HideSystemMarker(user.Markers, marker);
            if (changed) user.Markers.Changed(nameof(WorldMarkerManager.DisabledMarkers));
        }

        //Hide an auto-generated marker from the minimap and the 3D world. Returns true if newly disabled.
        //The in-world arrow is gated client-side by the owner's DisabledMarkers set
        //(WorldMarker.UpdateMarker -> MarkerEnabledInHierarchy); IsVisibleOnMinimap only affects the minimap.
        bool HideSystemMarker(WorldMarkerManager markers, WorldMarker marker)
        {
            marker.IsVisibleOnMinimap = false;
            if (markers.DisabledMarkers.Contains(marker)) return false;
            markers.DisabledMarkers.Add(marker);
            return true;
        }

        //A marker the player created by dropping a waypoint or clicking a coordinate link: no folder, and not
        //an auto-generated group/tutorial marker. These are the ones that would reveal navigable locations.
        static bool IsPlayerDroppedMarker(WorldMarker marker) =>
            string.IsNullOrEmpty(marker.UserDefinedFolderStructure) && !marker.GroupComposedWorldMarker && !marker.IsTutorialMarker;

        void HookSettlementMarkers(Settlement settlement)
        {
            foreach (var marker in settlement.Markers)
                marker.IsVisibleOnMinimap = false;
            settlement.Markers.Callbacks.OnAdd.Add(this.OnMarkerAdded);
        }

        void OnPropertyChanged(object sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(PropertyManager.MapEntries))
                PropertyManager.Obj.MapEntries = EmptyEntries;
        }

        //Hide all layers from VisibleLayers EXCEPT GroundPollutionSpread.
        //GroundPollutionSpread must stay visible so the client can request its Map data
        //for 3D water clarity rendering. Without it the client defaults to a "fully
        //polluted" state and renders water murky from the moment players connect.
        //This is safe for the roleplay goal: on a clean server GroundPollutionSpread
        //is always 0 everywhere (TailingsPollutionPuller resets it to 0 every tick
        //when no tailings exist), so a player opening it on the map sees a uniform
        //0% overlay that reveals no geographic information.
        void HideAllLayers()
        {
            var manager = WorldLayerManager.Obj;
            foreach (var layer in manager.Layers)
            {
                if (layer.Name == LayerNames.GroundPollutionSpread) continue;
                manager.UpdateLayerVisibility(layer, false);
            }
        }

        //Re-hide only layers that have become visible since the last sweep, skipping
        //GroundPollutionSpread which must stay visible for correct water rendering.
        //Checking IsVisible before calling UpdateLayerVisibility avoids unnecessary
        //Changed(VisibleLayers) notifications for layers that are already hidden.
        void HideVisibleLayers()
        {
            var manager = WorldLayerManager.Obj;
            foreach (var layer in manager.Layers)
                if (layer.IsVisible && layer.Name != LayerNames.GroundPollutionSpread)
                    manager.UpdateLayerVisibility(layer, false);
        }

        void PeriodicHide()
        {
            this.RemoveAllMinimapObjects();
            this.HideVisibleLayers();
            //Re-suppress markers: delete any newly dropped player markers and re-hide any auto-generated
            //marker a player re-enabled via the markers panel since the last sweep.
            foreach (var user in UserManager.Users)
                this.SuppressUserMarkers(user);
        }

        public string GetStatus()  => "All map overlays hidden";
        public string GetCategory() => Localizer.DoStr("Mods");
    }
}
