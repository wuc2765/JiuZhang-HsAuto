using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HsAuto.Decks;

namespace HsAuto.Core.Automation;

public sealed class GoldStudioDeckCoordinator
{
	private readonly Func<string, object, CancellationToken, Task<BridgeResponse>> _send;

	private readonly Func<bool> _authorized;

	private readonly Func<CancellationToken, Task> _delay;

	private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

	private int _menuRecoveries;

	public Func<CancellationToken, Task>? RestoreMainMenu { get; set; }

	public event Action<string>? Log;

	public GoldStudioDeckCoordinator(UnityBridgeClient client, Func<bool> authorized)
		: this((string c, object a, CancellationToken t) => client.SendAsync(c, a, 8000, t), authorized, (CancellationToken t) => Task.Delay(500, t))
	{
	}

	internal GoldStudioDeckCoordinator(Func<string, object, CancellationToken, Task<BridgeResponse>> send, Func<bool> authorized, Func<CancellationToken, Task> delay)
	{
		_send = send;
		_authorized = authorized;
		_delay = delay;
	}

	private async Task<JsonElement> Send(string command, object args, CancellationToken ct)
	{
		string reason = "";
		for (int attempt = 0; attempt < 60; attempt++)
		{
			ct.ThrowIfCancellationRequested();
			if (!_authorized())
			{
				throw new InvalidOperationException("金币号工作室授权已失效，停止卡组初始化。");
			}
			BridgeResponse bridgeResponse = await _send(command, args, ct);
			if (!bridgeResponse.Ok && (bridgeResponse.Error?.Contains("STUDIO_DECK_API_UNSUPPORTED", StringComparison.Ordinal) ?? false))
			{
				throw new GoldStudioDeckCompatibilityException(" " + command + ": " + bridgeResponse.Error);
			}
			if (!bridgeResponse.Ok)
			{
				throw new InvalidOperationException(command + ": " + bridgeResponse.Error);
			}
			if (!bridgeResponse.Data.TryGetProperty("ready", out var value) || value.ValueKind != JsonValueKind.False)
			{
				return bridgeResponse.Data;
			}
			reason = (bridgeResponse.Data.TryGetProperty("reason", out var value2) ? (value2.GetString() ?? "") : "");
			if (bridgeResponse.Data.TryGetProperty("requiresMainMenu", out var value3) && value3.ValueKind == JsonValueKind.True && RestoreMainMenu != null)
			{
				if (_menuRecoveries >= 2)
				{
					throw new InvalidOperationException("卡组准备期间反复离开主界面，已保留进度：" + reason);
				}
				_menuRecoveries++;
				Log?.Invoke("卡组准备被界面切换中断，先完成引导并返回主界面，再按已保存进度继续。");
				await RestoreMainMenu(ct);
			}
			await _delay(ct);
		}
		throw new InvalidOperationException("等待卡组数据就绪超时：" + reason);
	}

	private async Task<StudioManagedDeck[]> Read(CancellationToken ct)
	{
		return (await Send("studioDecks", new { }, ct)).GetProperty("decks").Deserialize<StudioManagedDeck[]>(Json) ?? throw new InvalidOperationException("卡组清单缺失。");
	}

	public async Task<IReadOnlyList<StudioManagedDeck>> EnsureAsync(GoldStudioDeckSetupState state, Action save, CancellationToken ct)
	{
		if (!_authorized())
		{
			return Array.Empty<StudioManagedDeck>();
		}
		_menuRecoveries = 0;
		if (state.Schema != 1 || (state.Initialized && !state.ResetCompleted) || (state.ResetCompleted && !state.ResetPlanned))
		{
			throw new InvalidOperationException("卡组初始化记录无效，已停止操作。");
		}
		StudioManagedDeck[] decks = await Read(ct);
		Dictionary<string, string> signatures = new Dictionary<string, string>();
		foreach (GoldStudioDeckTemplate template in GoldStudioDeckTemplates.All)
		{
			JsonElement jsonElement = await Send("validateStudioDeckCode", new
			{
				code = template.Code
			}, ct);
			signatures.Add(template.Code, jsonElement.GetProperty("signature").GetString());
		}
		if (signatures.Values.Distinct().Count() != GoldStudioDeckTemplates.All.Count)
		{
			throw new InvalidOperationException("工作室卡组代码重复。");
		}
		if (!state.ResetPlanned)
		{
			state.OriginalDecks = decks.ToList();
			state.ResetPlanned = true;
			save();
			Log?.Invoke($"首次初始化：已保存 {decks.Length} 副原卡组，开始按内部接口删除。");
		}
		if (!state.ResetCompleted)
		{
			foreach (StudioManagedDeck original in state.OriginalDecks)
			{
				decks = await Read(ct);
				if (decks.All((StudioManagedDeck d) => d.DeckId != original.DeckId))
				{
					continue;
				}
				await Send("deleteStudioDeck", new
				{
					deckId = original.DeckId,
					expectedName = original.Name,
					expectedSignature = original.Signature
				}, ct);
				bool removed = false;
				for (int attempt = 0; attempt < 60; attempt++)
				{
					await _delay(ct);
					decks = await Read(ct);
					if (decks.All((StudioManagedDeck d) => d.DeckId != original.DeckId))
					{
						removed = true;
						break;
					}
				}
				if (!removed)
				{
					throw new InvalidOperationException("等待删除卡组“" + original.Name + "”确认超时。");
				}
				Log?.Invoke("已删除原卡组：" + original.Name);
			}
			state.ResetCompleted = true;
			save();
		}
		foreach (GoldStudioDeckTemplate template2 in GoldStudioDeckTemplates.All.OrderBy((GoldStudioDeckTemplate t) => (!(t.Code == state.PendingCode)) ? 1 : 0))
		{
			StudioManagedDeck[] array = await Read(ct);
			decks = array;
			if (decks.Any((StudioManagedDeck d) => d.Signature == signatures[template2.Code] && !d.Saving))
			{
				if (state.PendingCode == template2.Code)
				{
					state.PendingCode = "";
					state.PendingName = "";
					state.BeforeImportIds.Clear();
					save();
				}
				continue;
			}
			if (state.PendingCode.Length > 0 && state.PendingCode != template2.Code)
			{
				throw new InvalidOperationException("存在其他未完成的卡组导入，停止操作以保留恢复记录。");
			}
			if (state.PendingCode.Length == 0)
			{
				state.PendingCode = template2.Code;
				state.PendingName = template2.Name;
				int num = 1;
				while (decks.Any((StudioManagedDeck d) => d.Name == state.PendingName))
				{
					state.PendingName = template2.Name + "·" + num;
					num++;
				}
				state.BeforeImportIds = decks.Select((StudioManagedDeck d) => d.DeckId).ToList();
				save();
			}
			StudioManagedDeck[] array2 = decks.Where((StudioManagedDeck d) => d.Name == state.PendingName && !state.BeforeImportIds.Contains(d.DeckId)).ToArray();
			if (array2.Length > 1)
			{
				throw new InvalidOperationException("未完成导入存在多个同名卡组，已停止操作。");
			}
			await Send("importStudioDeck", new
			{
				code = template2.Code,
				name = state.PendingName,
				resumeDeckId = (array2.SingleOrDefault()?.DeckId ?? 0)
			}, ct);
			bool removed = false;
			for (int attempt = 0; attempt < 100; attempt++)
			{
				await _delay(ct);
				JsonElement jsonElement2 = await Send("studioDecks", new { }, ct);
				if (!jsonElement2.GetProperty("ready").GetBoolean() || jsonElement2.GetProperty("importPending").GetBoolean())
				{
					continue;
				}
				if (jsonElement2.GetProperty("importSignature").GetString() == signatures[template2.Code])
				{
					string text = jsonElement2.GetProperty("importError").GetString();
					if (text != null && text.Length > 0)
					{
						throw new InvalidOperationException("导入“" + template2.Name + "”失败：" + text);
					}
				}
				decks = jsonElement2.GetProperty("decks").Deserialize<StudioManagedDeck[]>(Json);
				if (decks.Any((StudioManagedDeck d) => d.Signature == signatures[template2.Code] && !d.Saving))
				{
					removed = true;
					break;
				}
			}
			if (!removed)
			{
				throw new InvalidOperationException("等待导入“" + template2.Name + "”确认超时。");
			}
			state.PendingCode = "";
			state.PendingName = "";
			state.BeforeImportIds.Clear();
			save();
			Log?.Invoke("已按代码创建并核对：" + template2.Name);
		}
		decks = await Read(ct);
		StudioManagedDeck[] array3 = GoldStudioDeckTemplates.All.Select((GoldStudioDeckTemplate t) => decks.First((StudioManagedDeck d) => d.Signature == signatures[t.Code] && !d.Saving)).ToArray();
		state.PendingCode = "";
		state.PendingName = "";
		state.BeforeImportIds.Clear();
		state.Initialized = true;
		save();
		Log?.Invoke($"工作室卡组检查完成：{array3.Length} 副指定卡组已齐备，后续登录只补缺失卡组。");
		return array3;
	}

	public async Task<IReadOnlyList<string>> EnsurePresetAsync(string preset, GoldStudioDeckSetupState state, Action save, CancellationToken ct)
	{
		if (!_authorized())
		{
			throw new InvalidOperationException("金币号工作室授权已失效。");
		}
		string[] entries = GoldStudioDeckPreset.Parse(preset);
		if (entries.Length == 1 && entries[0] == "自动")
		{
			return Array.Empty<string>();
		}
		List<string> codes = entries.Where(GoldStudioDeckPreset.IsCode).ToList();
		if (codes.Count == 0)
		{
			return entries;
		}
		_menuRecoveries = 0;
		if (state.PendingCode.Length > 0)
		{
			codes.Remove(state.PendingCode);
			codes.Insert(0, state.PendingCode);
		}
		Dictionary<string, string> signatures = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string code in codes)
		{
			JsonElement jsonElement = await Send("validateStudioDeckCode", new { code }, ct);
			signatures[code] = jsonElement.GetProperty("signature").GetString() ?? throw new InvalidOperationException("卡组代码校验未返回卡牌内容。");
		}
		Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string code2 in codes)
		{
			StudioManagedDeck[] source = await Read(ct);
			StudioManagedDeck existing = source.FirstOrDefault((StudioManagedDeck d) => d.Signature == signatures[code2] && !d.Saving);
			if (existing == null)
			{
				if (state.PendingCode.Length == 0)
				{
					state.PendingCode = code2;
					int num = 1;
					do
					{
						state.PendingName = "工作室预设" + num++;
					}
					while (source.Any((StudioManagedDeck d) => d.Name == state.PendingName));
					state.BeforeImportIds = source.Select((StudioManagedDeck d) => d.DeckId).ToList();
					save();
				}
				StudioManagedDeck[] array = source.Where((StudioManagedDeck d) => d.Name == state.PendingName && !state.BeforeImportIds.Contains(d.DeckId)).ToArray();
				if (array.Length > 1)
				{
					throw new InvalidOperationException("预设卡组导入存在多个同名记录，已停止以保留卡组。");
				}
				await Send("importStudioDeck", new
				{
					code = code2,
					name = state.PendingName,
					resumeDeckId = (array.SingleOrDefault()?.DeckId ?? 0)
				}, ct);
				for (int attempt = 0; attempt < 100; attempt++)
				{
					await _delay(ct);
					JsonElement jsonElement2 = await Send("studioDecks", new { }, ct);
					if (jsonElement2.GetProperty("importPending").GetBoolean())
					{
						continue;
					}
					if (jsonElement2.GetProperty("importSignature").GetString() == signatures[code2])
					{
						string text = jsonElement2.GetProperty("importError").GetString();
						if (text != null && text.Length > 0)
						{
							throw new InvalidOperationException("导入预设卡组失败：" + text);
						}
					}
					source = jsonElement2.GetProperty("decks").Deserialize<StudioManagedDeck[]>(Json);
					existing = source.FirstOrDefault((StudioManagedDeck d) => d.Signature == signatures[code2] && !d.Saving);
					if (existing != null)
					{
						break;
					}
				}
				if (existing == null)
				{
					throw new InvalidOperationException("等待预设卡组保存超时，已保留导入进度。");
				}
				Log?.Invoke("已按代码创建并核对预设卡组：" + existing.Name);
			}
			names[code2] = existing.Name;
			if (state.PendingCode == code2)
			{
				state.PendingCode = "";
				state.PendingName = "";
				state.BeforeImportIds.Clear();
				save();
			}
		}
		return entries.Select((string e) => names.GetValueOrDefault(e, e)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}
}
