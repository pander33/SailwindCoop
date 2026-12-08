using System;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
	public sealed partial class DiceTableView
	{
		public bool ShowLiarHand;
		private Transform[] liarDice, liarCups;
		private bool showingLiar;
		private uint liarBoardRevision = uint.MaxValue;
		private bool liarHistory;
		private readonly float[] liarLift = new float[DiceGame.MaxSeats];
		private readonly bool[] closingFromReveal = new bool[DiceGame.MaxSeats];
		private bool liarLiftInitialized, lastLiarRevealed;
		private double liarLastTick;
		private string liarShakeMatch;
		private int liarShakeRound;
		private double liarShakeStartMs = -10000.0;
		private const double LiarShakeDurationMs = 550.0;
		private const float LiarLiftSpeed = 16f;
		private static readonly Quaternion CupDownRot = Quaternion.Euler(180f, 0f, 0f);
		private static readonly Quaternion CupLiftedRot = Quaternion.Euler(170f, 0f, 0f);
		internal const string LiarRules = "LIAR'S DICE - ones are NOT wild\nFive dice each. Raise quantity, or face at\nthe same quantity. Call Liar! to reveal.\nWrong bidder/caller loses one die. Last wins.";

		private void HideLiar()
		{
			if (!showingLiar) return;
			showingLiar = false; ShowLiarHand = false;
			liarLiftInitialized = false;
			lastLiarRevealed = false;
			Array.Clear(liarLift, 0, liarLift.Length);
			Array.Clear(closingFromReveal, 0, closingFromReveal.Length);
			liarLastTick = 0.0;
			liarShakeMatch = null;
			liarShakeRound = 0;
			liarShakeStartMs = -10000.0;
			foreach (var die in liarDice) die.gameObject.SetActive(false);
			for (int i = 1; i < liarCups.Length; i++) liarCups[i].gameObject.SetActive(false);
			cup.localPosition = new Vector3(CupX, .025f, .1f); cup.gameObject.SetActive(true);
			boardRevision = uint.MaxValue;
		}
		private void ApplyLiar(DiceStateMsg state, long tick)
		{
			if (liarDice == null)
			{
				liarDice = new Transform[25]; liarCups = new Transform[5]; liarCups[0] = cup;
				for (int i = 0; i < liarDice.Length; i++)
					liarDice[i] = Sculpt(top, "Liar die", DiceVisuals.DieMesh(), Vector3.zero, materials[2]);
				for (int i = 1; i < liarCups.Length; i++)
				{
					liarCups[i] = Sculpt(top, "Crew dice cup", DiceVisuals.CupMesh(), Vector3.zero, materials[6]);
					Sculpt(liarCups[i], "Cup brass bands", DiceVisuals.CupBands(), Vector3.zero, materials[7]);
				}
			}
			showingLiar = true; presentingRoll = false;
			if (state.BoatIndex == BoatLocator.NoBoat) Root.transform.position = CoordSpace.RealToLocal(new Vector3(state.X, state.Y, state.Z));
			double smoothTick = ResolveSmoothTick(state, tick);
			double elapsed = ComputeElapsedMs(state, smoothTick);
			float dt = liarLastTick > 0.0 ? Mathf.Clamp((float) ((smoothTick - liarLastTick) * 0.001), 0f, 0.1f) : 0f;
			liarLastTick = smoothTick;

			float open = ComputeTableOpen(state, elapsed);
			top.localRotation = Quaternion.Euler((1 - open) * 85, 0, 0);
			for (int i = 0; i < legs.Length; i++) legs[i].localRotation = Quaternion.Euler((1 - open) * (i < 2 ? 85 : -85), 0, 0);
			foreach (var die in dice) die.gameObject.SetActive(false);

			if (liarShakeMatch != state.MatchId)
			{
				liarShakeMatch = state.MatchId;
				liarShakeRound = state.LiarRound;
				liarShakeStartMs = -10000.0;
				lastLiarRevealed = false;
				Array.Clear(closingFromReveal, 0, closingFromReveal.Length);
			}
			else if (state.LiarRound != liarShakeRound)
			{
				liarShakeRound = state.LiarRound;
				if (state.LiarRound > 0 && state.Phase == (byte) DicePhase.LiarBidding)
				{
					liarShakeStartMs = smoothTick;
					if (!initial) PlayKnock(.35f, 1.15f);
				}
			}

			double shakeAgeMs = smoothTick - liarShakeStartMs;
			float shakeProgress = shakeAgeMs >= 0.0 && shakeAgeMs < LiarShakeDurationMs
				? (float) (shakeAgeMs / LiarShakeDurationMs)
				: 1f;
			bool shaking = shakeProgress < 1f && state.Phase == (byte) DicePhase.LiarBidding;
			float shakeEnv = shaking ? (1f - shakeProgress) * (1f - shakeProgress) : 0f;

			CoopBehaviour coop = CoopBehaviour.Instance;
			uint me = SessionGateway.LocalNetId(coop != null ? coop.Net : null);
			int local = Array.FindIndex(state.Players, p => p.NetId == me);
			bool peek = ShowLiarHand && state.Phase == (byte) DicePhase.LiarBidding;
			float liftAlpha = dt > 0f ? 1f - Mathf.Exp(-LiarLiftSpeed * dt) : 0f;

			bool reveal = state.LiarRevealed && state.Phase != (byte) DicePhase.Lobby && state.Phase != (byte) DicePhase.Unfolding;
			bool exitedReveal = lastLiarRevealed && !reveal;
			lastLiarRevealed = reveal;

			for (int seat = 0; seat < 5; seat++)
			{
				if (reveal)
					closingFromReveal[seat] = false;
				else if (exitedReveal && liarLiftInitialized && liarLift[seat] > 0.05f)
					closingFromReveal[seat] = true;

				bool activeCup = seat < Math.Max(1, state.Players.Length);
				bool lifted = reveal || (peek && seat == local);
				float targetLift = lifted ? 1f : 0f;
				if (!liarLiftInitialized)
					liarLift[seat] = targetLift;
				else if (liftAlpha > 0f)
				{
					liarLift[seat] = Mathf.Lerp(liarLift[seat], targetLift, liftAlpha);
					if (Mathf.Abs(liarLift[seat] - targetLift) < 0.001f)
						liarLift[seat] = targetLift;
				}
				if (closingFromReveal[seat] && liarLift[seat] <= 0.05f)
					closingFromReveal[seat] = false;

				var c = liarCups[seat];
				c.gameObject.SetActive(activeCup);
				Vector3 basePos = new Vector3(-.24f + seat * .12f, .025f + DiceVisuals.CupHeight, -.205f);
				Vector3 liftOffset = Vector3.up * (0.055f * liarLift[seat]);
				bool seatHasDice = seat < state.DiceLeft.Length && state.DiceLeft[seat] > 0;
				if (shaking && activeCup && seatHasDice && !lifted && !closingFromReveal[seat])
				{
					float phaseSeed = seat * 1.7f;
					float osc = Mathf.Sin(shakeProgress * Mathf.PI * 10f + phaseSeed);
					float osc2 = Mathf.Cos(shakeProgress * Mathf.PI * 8f + phaseSeed);
					Vector3 shakePos = new Vector3(osc * 0.0045f * shakeEnv, Mathf.Abs(osc2) * 0.004f * shakeEnv, osc2 * 0.0035f * shakeEnv);
					Quaternion shakeRot = Quaternion.Euler(osc2 * 7f * shakeEnv, 0f, osc * 9f * shakeEnv);
					c.localPosition = basePos + liftOffset + shakePos;
					c.localRotation = Quaternion.Slerp(CupDownRot, CupLiftedRot, liarLift[seat]) * shakeRot;
				}
				else
				{
					c.localPosition = basePos + liftOffset;
					c.localRotation = Quaternion.Slerp(CupDownRot, CupLiftedRot, liarLift[seat]);
				}

				for (int die = 0; die < 5; die++)
				{
					int index = seat * 5 + die; byte face = state.LiarHands[index]; var visual = liarDice[index];
					bool showDie = face > 0 && (reveal || (seat == local && !closingFromReveal[seat] && (peek || (state.Phase == (byte) DicePhase.LiarBidding && liarLift[seat] > 0.15f))));
					visual.gameObject.SetActive(showDie);
					visual.localPosition = new Vector3(TrayX + (die - 2) * .07f, .047f, reveal ? -.11f + seat * .055f : 0);
					visual.localRotation = FaceRotation(face);
				}
				coins[seat].gameObject.SetActive(state.Stake > 0 && seat < state.Players.Length);
			}
			liarLiftInitialized = true;
			initial = false;
			if (state.Revision != liarBoardRevision) ShowHistory = false;
			if (state.Revision == liarBoardRevision && liarHistory == ShowHistory) return;
			liarBoardRevision = state.Revision; liarHistory = ShowHistory;
			board.Page(ShowHistory ? LiarRules + "\n" + HistoryText : LiarBoard(state));
		}
		internal static string LiarBoard(DiceStateMsg state)
		{
			var text = new StringBuilder("LIAR'S DICE | round " + state.LiarRound + "\n");
			text.AppendLine(state.LiarQuantity == 0 ? "Raise a bid. Ones are not wild." : "Bid: " + state.LiarQuantity + " x " + state.LiarFace + " (" + state.Players[state.LiarSeat].Name + ")");
			if (state.Phase == (byte) DicePhase.Completed)
				text.AppendLine("Winner: " + state.Players.First(p => p.Scores[0] == 1).Name);
			else if (state.LiarRevealed)
				text.AppendLine("Found " + state.LiarActual + "; " + state.Players[state.LiarLoser].Name + " loses a die");
			else if (state.Phase == (byte) DicePhase.Paused) text.AppendLine("Paused - confirm ready to resume");
			else if (state.Phase == (byte) DicePhase.Lobby) text.AppendLine("Join, then click Ready to play");
			else text.AppendLine(state.Players.Length > state.Seat ? "Turn: " + state.Players[state.Seat].Name : "Waiting for crew");
			for (int i = 0; i < state.Players.Length; i++)
			{
				var p = state.Players[i];
				text.AppendLine((i + 1) + ". " + (p.Name.Length > 16 ? p.Name.Substring(0, 16) : p.Name) + " | " +
					(state.Phase == (byte) DicePhase.Lobby ? (p.Ready ? "ready" : "not ready") : state.DiceLeft[i] + " dice"));
			}
			text.Append(state.LiarRevealed ? "Read the reveal, then Next round" : "Hold P in close view: peek at your dice");
			return text.ToString();
		}
	}
}
