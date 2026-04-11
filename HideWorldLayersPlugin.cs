namespace Eco.Mods.HideWorldLayers
{
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Reflection;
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
            DiscoveryManager.NewItemsDiscoveredEvent.Add(this.HideAllLayers);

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

            //--- Periodic sweep to remove any minimap objects re-added between event-driven hooks ---
            this.hideWorker = PeriodicWorkerFactory.CreateWithInterval(TimeSpan.FromSeconds(1), this.RemoveAllMinimapObjects);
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
            foreach (var marker in user.Markers.List)
                marker.IsVisibleOnMinimap = false;
            user.Markers.List.Callbacks.OnAdd.Add(this.OnMarkerAdded);
        }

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

        void HideAllLayers()
        {
            var manager = WorldLayerManager.Obj;
            foreach (var layer in manager.Layers)
                manager.UpdateLayerVisibility(layer, false);
        }

        public string GetStatus()  => "All map overlays hidden";
        public string GetCategory() => Localizer.DoStr("Mods");
    }
}
