namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private AdminObservationController _adminObservation;
        internal AdminObservationController AdminObservation => _adminObservation ?? (_adminObservation=new AdminObservationController(this));
        internal bool AdminObservationActive => _adminObservation?.IsActive==true;
        internal bool AdminObservationInputBlocked => _adminObservation?.InputBlocked==true;
        internal void NotifyAdminObservation(string message) => _notifications?.Add(message);
    }
}
