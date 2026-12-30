using System;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One callback attached to the existing in-flight wallet delta, not a second journal.
    // A cumulative ACK can include a refused delta. Only the matching server WAL
    // receipt authorizes a projection after that balance has actually been applied.
    internal sealed class VirtualCrewBookPayment : ITradeBookPayment
    {
        private readonly Guid _id;
        private readonly Func<bool> _current;
        private Action _apply;
        private bool _proved;

        internal VirtualCrewBookPayment(Guid id,Func<bool> current,Action apply)
        { _id=id;_current=current;_apply=apply; }

        public void Observe(Guid id,byte status,ulong op)
        {
            if(_apply==null||id!=_id||id==Guid.Empty)return;
            _proved=op!=0&&(status==(byte)OperationReceiptStatus.Applied||status==(byte)OperationReceiptStatus.DuplicateCached);
        }
        public void Finish()
        {
            var apply=_apply;_apply=null;
            if(_proved&&apply!=null&&_current()) apply();
        }
    }
}
