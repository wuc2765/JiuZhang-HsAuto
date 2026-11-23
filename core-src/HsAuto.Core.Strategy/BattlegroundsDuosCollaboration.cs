using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HsAuto.Core.Configuration;
using HsAuto.Core.Models;

namespace HsAuto.Core.Strategy;

internal sealed class BattlegroundsDuosCollaboration
{
	internal const string Marker = "hsauto.duosCollaboration";

	private string _failedAction = "";

	private string _scope = "";

	private int _passesThisTurn;

	public BotAction? Decide(BattlegroundsGameState state, BotSettings settings)
	{
		BattlegroundsDuosState duo = state.Duos;
		bool flag = state.Phase != BattlegroundsPhase.Recruit || state.DiscoverOptions.Count > 0 || (object)duo == null || !duo.Ready || duo.OptionsPacketId <= 0;
		if (!flag)
		{
			int teammateHandCount = duo.TeammateHandCount;
			bool flag2 = ((teammateHandCount < 0 || teammateHandCount >= 10) ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			return null;
		}
		string text = state.MatchId + ":" + state.Turn;
		if (_scope != text)
		{
			_scope = text;
			_failedAction = "";
			_passesThisTurn = 0;
		}
		if (_passesThisTurn >= 3)
		{
			return null;
		}
		BattlegroundsEntity[] theirs = (from c in duo.Board.Concat(duo.Hand)
			where !c.IsGolden && !c.IsSpell
			select c).ToArray();
		BattlegroundsEntity[] ours = (from c in state.Board.Concat(state.Hand)
			where !c.IsGolden && !c.IsSpell
			select c).ToArray();
		foreach (BattlegroundsEntity card in state.Hand.OrderByDescending(Utility))
		{
			if (Utility(card) <= 0.0)
			{
				break;
			}
			if (!int.TryParse(card.EntityId, out var id))
			{
				continue;
			}
			BattlegroundsDuosPassOption battlegroundsDuosPassOption = duo.PassOptions.FirstOrDefault((BattlegroundsDuosPassOption p) => p.EntityId == id && p.CardId == card.CardId);
			if ((object)battlegroundsDuosPassOption != null && battlegroundsDuosPassOption.Cost >= 0 && battlegroundsDuosPassOption.Cost <= state.Gold)
			{
				BotAction botAction = Action(state, card, BotActionType.PassToTeammate, (Copies(card, theirs) >= 2) ? "给队友传递三连所需随从" : "给队友传递配对或补场随从");
				if (Key(botAction) != _failedAction)
				{
					return botAction;
				}
			}
		}
		if (settings.AllowBuy && state.Board.Count >= 4 && state.Hand.Count < 9 && duo.TeammateHandCount < 9)
		{
			BattlegroundsEntity battlegroundsEntity = state.Shop.FirstOrDefault((BattlegroundsEntity c) => !c.IsGolden && !c.IsSpell && c.Cost >= 0 && c.Cost + 1 <= state.Gold && Copies(c, theirs) >= 2 && Copies(c, ours) < 2 && c.Tags.GetValueOrDefault("unity.buyTargetAvailable") != "False");
			if ((object)battlegroundsEntity != null)
			{
				BotAction botAction2 = Action(state, battlegroundsEntity, BotActionType.BuyMinion, "为队友购买三连所需随从");
				if (Key(botAction2) != _failedAction)
				{
					return botAction2;
				}
			}
		}
		return null;
		static int Copies(BattlegroundsEntity battlegroundsEntity2, IEnumerable<BattlegroundsEntity> cards)
		{
			return cards.Count((BattlegroundsEntity c) => c.CardId == battlegroundsEntity2.CardId);
		}
		double Utility(BattlegroundsEntity battlegroundsEntity2)
		{
			if (battlegroundsEntity2.IsGolden || battlegroundsEntity2.IsSpell || string.IsNullOrWhiteSpace(battlegroundsEntity2.CardId))
			{
				return 0.0;
			}
			int num = Copies(battlegroundsEntity2, ours);
			int num2 = Copies(battlegroundsEntity2, theirs);
			if (num2 >= 2 && num < 2)
			{
				return 100.0;
			}
			if (num2 == 1 && num < 2 && state.Board.Count >= 5)
			{
				return 40.0;
			}
			if (state.Board.Count == 7 && duo.Board.Count < 7 && num < 2)
			{
				return 20 + battlegroundsEntity2.TavernTier;
			}
			return 0.0;
		}
	}

	private static BotAction Action(BattlegroundsGameState state, BattlegroundsEntity card, BotActionType type, string reason)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(card.Tags)
		{
			["hsauto.duosCollaboration"] = "True",
			["unity.cardId"] = card.CardId,
			["unity.entityId"] = card.EntityId,
			["duos.playerId"] = state.Tags.GetValueOrDefault("localPlayerId", "0"),
			["duos.turn"] = state.Turn.ToString(CultureInfo.InvariantCulture),
			["duos.optionsPacketId"] = state.Duos.OptionsPacketId.ToString(CultureInfo.InvariantCulture)
		};
		if (type == BotActionType.BuyMinion)
		{
			dictionary["hsauto.nativeBattlegroundsAction"] = "buy";
		}
		return new BotAction
		{
			Type = type,
			SourceEntityId = card.EntityId,
			Parameters = dictionary,
			Reason = reason + "：" + ((card.Name.Length > 0) ? card.Name : card.CardId)
		};
	}

	private static string Key(BotAction action)
	{
		return action.Type.ToString() + ":" + action.SourceEntityId + ":" + action.Parameters.GetValueOrDefault("duos.optionsPacketId");
	}

	public void Succeeded(BotAction action)
	{
		if (action.Type == BotActionType.PassToTeammate)
		{
			_passesThisTurn++;
		}
		_failedAction = "";
	}

	public void Failed(BotAction action)
	{
		_failedAction = Key(action);
	}
}
