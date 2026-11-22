// ============================================================================
// AutoEventPush.ExternalSlot.cs
//
// 「外部货币」判定：某个币槽被成本用到，但活动内没有任何生成器能产出它。
//
// 为什么需要它：
//   数据实证 —— money 活动的 lte_money_r_darwinium_cube 成本是 1 个 c 槽
//   （达尔文币＝付费货币），活动内 5 个生成器的产出槽是 a/b/e/f，都产不出 c。
//   旧逻辑会把它当成「一个买不起的目标」永远留在待办里，
//   导致「买完全部研究节点」这个目标永远差 1 个。
//   正确做法：识别出来后从「必买目标」里剔除，并在诊断里说明。
//
// 判定规则（通用，不写死活动名或币种名）：
//   槽 s 是外部货币 ⇔ 有节点以 s 为成本，且没有任何生成器以 s 为产出
//
// 实现注意：这里**不依赖 AutoBuy**（离线自测工程不链接它），
//   只走本文件已有的反射工具 + _nodes 快照里的信息。
// ============================================================================
using System;
using System.Collections;
using System.Reflection;

namespace CtsAgent
{
    internal sealed partial class AutoEventPush
    {
        /// <summary>每槽是否「活动内产不出」——由 RefreshExternalSlots 在快照里重算。</summary>
        private readonly bool[] _externalSlots = new bool[4];

        /// <summary>诊断用：被标记为外部货币的槽位字母。</summary>
        public string ExternalSlotText { get { return _externalSlotText; } }
        private string _externalSlotText = "";

        /// <summary>
        /// 重算外部货币标记。
        ///
        /// 数据来源：快照里每个「可反复购买」节点（生成器）的 UnitIncomeLog 落在哪个槽 ——
        /// 但 UnitIncomeLog 只是数值，没记槽位。所以这里从节点自身的产出反推：
        /// 对每个 Repeatable 节点，读它的 baseIncomeRate 全部非零分量所在的槽。
        ///
        /// 为避免依赖快照外的枚举，本方法要求调用方已填充 _nodes（含 Repeatable / SlotIdx）。
        /// 生成器的产出槽通过 ItemStatic.IncomeSlot 传递（见 AutoEventPush.Graph.cs）。
        /// </summary>
        private void RefreshExternalSlots()
        {
            for (int s = 0; s < 4; s++) _externalSlots[s] = false;
            _externalSlotText = "";
            if (_nodes == null || _nodes.Length == 0) return;

            var usedAsCost = new bool[4];
            var hasProducer = new bool[4];

            for (int i = 0; i < _nodes.Length; i++)
            {
                Node n = _nodes[i];
                // 成本槽：所有可能被买的节点
                if (n.InGoal || n.Repeatable)
                {
                    int cs = n.SlotIdx;
                    if (cs >= 0 && cs < 4) usedAsCost[cs] = true;
                }
                // 产出槽：可反复购买的生成器，且它确实能算出单位收入
                if (n.Repeatable && n.UnitIncomeLog > NegInf)
                {
                    int ps = n.IncomeSlotIdx;
                    if (ps >= 0 && ps < 4) hasProducer[ps] = true;
                }
            }

            for (int s = 0; s < 4; s++)
            {
                if (!usedAsCost[s]) continue;
                if (hasProducer[s]) continue;
                _externalSlots[s] = true;
                _externalSlotText += SlotNames[s];
            }
        }

        /// <summary>某节点是否因为「成本含外部货币」而永久买不起。</summary>
        private bool IsCostExternal(int index)
        {
            if (_nodes == null || index < 0 || index >= _nodes.Length) return false;
            int slot = _nodes[index].SlotIdx;
            return slot >= 0 && slot < 4 && _externalSlots[slot];
        }
    }
}
