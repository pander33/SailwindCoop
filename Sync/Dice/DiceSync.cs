using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
	public sealed class DiceTable
	{
		public DiceStateMsg State;
		public DiceTableView View;
		public Transform Boat;
	}

	/// <summary>Client presentation of WorldServer-owned tables, with no local game or wallet authority.</summary>
	public sealed class DiceSync
	{
		private readonly NetClock sessionClock;
		private readonly Dictionary<uint, DiceTable> tables = new Dictionary<uint, DiceTable>();
		private uint requestId;
		private bool worldLoaded;
		private bool _baselineRequested;
		private const string HistoryUnavailable = "Match history is not available on this WorldServer.";
		// Development builds of protocol 92 kept table places in the save under this key.
		private const string LegacyTablesKey = "SailwindCoop.DiceTables";
		public string JournalText = HistoryUnavailable;
		public Dictionary<uint, DiceTable>.ValueCollection Tables => tables.Values;
		public int TableCount => tables.Count;
		public DiceTableInput Input { get; }
		public DiceSync(NetClock sessionClock)
		{
			this.sessionClock = sessionClock ?? throw new ArgumentNullException(nameof(sessionClock));
			Input = new DiceTableInput(this);
		}
		public void Clear()
		{
			JournalText = HistoryUnavailable;
			foreach (var table in tables.Values) table.View?.Dispose();
			tables.Clear();
			Input.Clear();
			worldLoaded = false;
			_baselineRequested = false;
		}
		public void Tick()
		{
			bool loaded = GameState.playing && !GameState.currentlyLoading;
			if (!SessionGateway.IsConnected() || !loaded)
			{
				_baselineRequested = false;
				if (worldLoaded) Clear();
				return;
			}
			worldLoaded = true;
			// A catch-up replay is a receive phase and cannot consume the live request.
			if (!_baselineRequested && SessionGateway.IsGameplayConnected())
			{
				_baselineRequested = true;
				SessionGateway.Send(new DiceRequestMsg { Action = DiceAction.RequestBaseline }, DeliveryMethod.ReliableOrdered);
			}
			long tick = sessionClock.ServerTick;
			foreach (var table in tables.Values)
			{
				var boat = BoatLocator.FindByIndex(table.State.BoatIndex);
				if (boat == null && table.State.BoatIndex != BoatLocator.NoBoat)
				{
					table.View?.Dispose(); table.View = null; continue;
				}
				if (table.View == null || table.Boat != boat)
				{
					table.View?.Dispose(); table.Boat = boat;
					table.View = new DiceTableView(boat, table.State);
				}
				table.View.Apply(table.State, tick);
			}
			Input.ObservePresence();
		}
		private void Drop(DiceTable table)
		{
			table.View?.Dispose(); table.View = null;
			tables.Remove(table.State.TableId); Input.Forget(table);
		}
		public void WorldChanging()
		{
			Clear();
			GameState.modData?.Remove(DiceJournal.SaveKey);
			GameState.modData?.Remove(LegacyTablesKey);
		}
		public void Receive(INetMessage message, NetPeer peer)
		{
			if (!SessionGateway.IsDedicatedPlaying || !SessionGateway.IsFromServer(peer)) return;
			if (message is DiceStateMsg state)
			{
				bool known = tables.TryGetValue(state.TableId, out var existing);
				if (known && state.Revision <= existing.State.Revision) return;
				if (state.Phase == (byte) DicePhase.Removed) { if (known) Drop(existing); }
				else if (known)
				{
					existing.State = state;
					existing.View?.ObservePresentation(state);
				}
				else tables.Add(state.TableId, new DiceTable { State = state });
			}
			else if (message is DiceBaselineMsg baseline)
			{
				foreach (var table in tables.Values.Where(t => !baseline.Tables.Contains(t.State.TableId) && t.State.Revision <= baseline.Revision).ToArray())
					Drop(table);
			}
			else if (message is DiceJournalMsg history && !string.IsNullOrWhiteSpace(history.Text))
				JournalText = history.Text;
			else if (message is DiceResultMsg result && result.Detail != "") CoopBehaviour.Notice(result.Detail);
		}
		public void Request(DiceTable table, DiceAction action, byte mask = 0, bool flag = true, ushort boat = 0, Vector3 position = default, float yaw = 0, ushort stake = 0)
		{
			if (!SessionGateway.IsGameplayConnected()) return;
			var state = table?.State;
			var request = new DiceRequestMsg
			{
				Action = action, TableId = state?.TableId ?? 0, Epoch = state?.Epoch ?? 0,
				RequestId = ++requestId, Revision = state?.Revision ?? 0, TurnId = state?.TurnId ?? 0,
				MatchId = state?.MatchId ?? "", Mask = mask, Flag = flag, BoatIndex = boat,
				X = position.x, Y = position.y, Z = position.z, Yaw = yaw, Stake = stake
			};
			SessionGateway.Send(request, DeliveryMethod.ReliableOrdered);
		}
	}
}
