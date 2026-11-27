using System.Collections.Generic;

namespace FlowableWrapper.Application.Slots
{
    /// <summary>
    /// 选人快照（用于审计记录）
    /// </summary>
    public class SlotSelectionSnapshot
    {
        public string SlotKey { get; set; }
        public string Label { get; set; }
        public List<string> Users { get; set; } = new List<string>();
    }
}
