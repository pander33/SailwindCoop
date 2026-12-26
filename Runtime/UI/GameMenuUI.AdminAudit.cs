using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private const string AdminAuditAction = "workbench.audit";
        private Guid _adminAuditRequest;
        private float _adminAuditSentAt;
        private string _adminAuditSummary;
        private string[] _adminAuditPages;
        private bool _adminAuditCanCopy;
        private int _adminAuditPageIndex;

        private void ResetAdminAudit()
        {
            _adminAuditRequest = Guid.Empty;
            _adminAuditSentAt = 0f;
            _adminAuditSummary = null;
            _adminAuditPages = null;
            _adminAuditCanCopy = false;
            _adminAuditPageIndex = 0;
        }

        private void SetAdminAuditSummary(string text, bool canCopy)
        {
            _adminAuditSummary = AdminAuditText.Clean(text);
            _adminAuditPages = AdminAuditText.Pages(_adminAuditSummary);
            _adminAuditCanCopy = canCopy;
            _adminAuditPageIndex = 0;
        }

        private void RequestAdminAudit()
        {
            if (!CheckAdminScope() || _adminAuditRequest != Guid.Empty) return;
            var workbench = _coop.Dedicated.AdminWorkbench;
            var grant = workbench.Grant;
            if (grant == null || !workbench.HasAction(AdminAuditAction)) return;
            ResetAdminAudit();
            var request = new AdminWorkbenchRequest
            {
                RequestId = Guid.NewGuid(), RunId = grant.RunId,
                Phase = AdminWorkbenchPhase.Query, ActionId = AdminAuditAction
            };
            if (!workbench.Send(request))
            {
                SetAdminAuditSummary("Could not request the activity log. Try Refresh.", false);
                return;
            }
            _adminAuditRequest = request.RequestId;
            _adminAuditSentAt = Time.unscaledTime;
        }

        private string BuildAdminAudit(List<Entry> rows, out Entry primary)
        {
            primary = default;
            var workbench = _coop.Dedicated.AdminWorkbench;
            if (_adminAuditRequest != Guid.Empty)
            {
                if (workbench.TryTake(_adminAuditRequest, out AdminWorkbenchReply reply))
                {
                    _adminAuditRequest = Guid.Empty;
                    if (reply.ActionId != AdminAuditAction || reply.RunId != workbench.Grant?.RunId)
                        SetAdminAuditSummary("Activity reply belongs to a different request or run.", false);
                    else if (reply.Code == AdminWorkbenchCode.Ok)
                        SetAdminAuditSummary(string.IsNullOrEmpty(reply.Message) ? "No recent activity this run." : reply.Message, true);
                    else SetAdminAuditSummary(reply.Code + ": " + reply.Message, false);
                }
                else if (Time.unscaledTime - _adminAuditSentAt >= 12f)
                {
                    _adminAuditRequest = Guid.Empty;
                    SetAdminAuditSummary("No reply. Refresh to request the log again.", false);
                }
            }

            rows.Add(AdminEntry("Refresh log", AdminAuditAction, RequestAdminAudit, _adminAuditRequest == Guid.Empty));
            if (_adminAuditCanCopy)
                rows.Add(AdminEntry("Copy recent log", AdminAuditAction, () => GUIUtility.systemCopyBuffer = _adminAuditSummary));
            if (_adminAuditRequest != Guid.Empty) return "Requesting recent activity...";
            if (_adminAuditPages == null) return "Recent activity for this server run.";
            _adminAuditPageIndex = Math.Max(0, Math.Min(_adminAuditPageIndex, _adminAuditPages.Length - 1));
            SetPager(_adminAuditPageIndex, _adminAuditPages.Length, delta => { _adminAuditPageIndex += delta; Refresh(); });
            return _adminAuditPages[_adminAuditPageIndex];
        }
    }
}
