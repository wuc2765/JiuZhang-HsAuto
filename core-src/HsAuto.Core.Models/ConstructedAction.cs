using System.Collections.Generic;

namespace HsAuto.Core.Models;

public sealed record ConstructedAction
{
	public ConstructedActionType Type { get; set; }

	public string? SourceEntityId { get; set; }

	public string? TargetEntityId { get; set; }

	public int? OptionIndex { get; set; }

	public double Confidence { get; set; } = 1.0;

	public string Reason { get; set; } = "";

	public IReadOnlyDictionary<string, string> Parameters { get; set; } = new Dictionary<string, string>();

	public int? ExpectedCost { get; set; }

	public string AtomicSequenceId { get; set; } = "";

	public int AtomicStepIndex { get; set; }

	public IReadOnlyDictionary<string, double> ScoreBreakdown { get; set; } = new Dictionary<string, double>();

	public override string ToString()
	{
		string text = (string.IsNullOrWhiteSpace(SourceEntityId) ? "" : (" " + SourceEntityId));
		string text2 = (string.IsNullOrWhiteSpace(TargetEntityId) ? "" : ("，目标 " + TargetEntityId));
		string text3 = (string.IsNullOrWhiteSpace(Reason) ? "" : ("：" + Reason));
		return ActionTypeLabel(Type) + text + text2 + text3;
	}

	private static string ActionTypeLabel(ConstructedActionType type)
	{
		return type switch
		{
			ConstructedActionType.NoOp => "无操作", 
			ConstructedActionType.Wait => "等待", 
			ConstructedActionType.MulliganKeep => "起手保留", 
			ConstructedActionType.MulliganReplace => "起手换掉", 
			ConstructedActionType.ConfirmMulligan => "确认起手", 
			ConstructedActionType.PlayCard => "打出手牌", 
			ConstructedActionType.PlayCardWithTarget => "指定目标出牌", 
			ConstructedActionType.Attack => "攻击", 
			ConstructedActionType.UseHeroPower => "使用英雄技能", 
			ConstructedActionType.UseHeroPowerWithTarget => "指定目标英雄技能", 
			ConstructedActionType.UseLocation => "激活地标", 
			ConstructedActionType.UseLocationWithTarget => "指定目标激活地标", 
			ConstructedActionType.TradeCard => "交易卡牌", 
			ConstructedActionType.InternalOption => "执行客户端合法特殊操作", 
			ConstructedActionType.ChooseOption => "选择选项", 
			ConstructedActionType.EndTurn => "结束回合", 
			ConstructedActionType.CancelPendingInput => "取消待定输入", 
			ConstructedActionType.Concede => "认输", 
			_ => type.ToString(), 
		};
	}
}
