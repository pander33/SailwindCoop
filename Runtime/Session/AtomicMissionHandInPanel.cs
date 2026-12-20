using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    // The regular PortDude/menu/Harmony paths do not call this staged panel.
    // Its owner may open the view to review a prior result, even without a new observation.
    internal static partial class AtomicMissionHandInPanel
    {
        internal static void Draw(AtomicMissionHandInClient client, Func<WorldAdminEnvelopeMsg, bool> sendReliableMarket,
            bool explicitlyOpen = false) =>
            Render(client, explicitlyOpen, sendReliableMarket, text => GUILayout.Label(text), text => GUILayout.Button(text));
    }
}
