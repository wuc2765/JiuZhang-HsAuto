using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HsAuto.Core.Exporting;

public static class AccountInformationExporter
{
	private static readonly string[] Headers = new string[7] { "账号", "Token", "区域", "等级", "金币", "粉尘", "竞技场门票" };

	private const string ContentTypes = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">\n  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n  <Default Extension=\"xml\" ContentType=\"application/xml\"/>\n  <Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>\n  <Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>\n  <Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>\n  <Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>\n  <Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/>\n</Types>";

	private const string RootRelationships = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>\n  <Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>\n  <Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/>\n</Relationships>";

	private const string Workbook = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">\n  <sheets><sheet name=\"账号信息\" sheetId=\"1\" r:id=\"rId1\"/></sheets>\n</workbook>";

	private const string WorkbookRelationships = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>\n  <Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>\n</Relationships>";

	private const string Styles = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">\n  <fonts count=\"2\">\n    <font><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font>\n    <font><b/><color rgb=\"FFFFFFFF\"/><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font>\n  </fonts>\n  <fills count=\"3\">\n    <fill><patternFill patternType=\"none\"/></fill>\n    <fill><patternFill patternType=\"gray125\"/></fill>\n    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF2563EB\"/><bgColor indexed=\"64\"/></patternFill></fill>\n  </fills>\n  <borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>\n  <cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>\n  <cellXfs count=\"2\">\n    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"><alignment vertical=\"center\"/></xf>\n    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\"><alignment horizontal=\"center\" vertical=\"center\"/></xf>\n  </cellXfs>\n  <cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>\n</styleSheet>";

	private const string AppProperties = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\">\n  <Application>HsAuto</Application>\n</Properties>";

	private const string CoreProperties = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n  <dc:creator>HsAuto</dc:creator>\n  <dc:title>账号信息导出</dc:title>\n</cp:coreProperties>";

	public static AccountInformationExportFormat ResolveFormat(string? fileName)
	{
		string extension = Path.GetExtension(fileName ?? "");
		if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
		{
			return AccountInformationExportFormat.Json;
		}
		if (extension.Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
		{
			return AccountInformationExportFormat.Xlsx;
		}
		return AccountInformationExportFormat.Text;
	}

	public static byte[] Create(IReadOnlyList<AccountInformationExportRow> accounts, AccountInformationExportFormat format)
	{
		ArgumentNullException.ThrowIfNull(accounts, "accounts");
		return format switch
		{
			AccountInformationExportFormat.Json => CreateJson(accounts), 
			AccountInformationExportFormat.Xlsx => CreateXlsx(accounts), 
			_ => CreateText(accounts), 
		};
	}

	private static byte[] CreateText(IReadOnlyList<AccountInformationExportRow> accounts)
	{
		IEnumerable<string> values = accounts.Select((AccountInformationExportRow account) => string.Join('\t', "账号=" + SanitizeTextField(account.Account), "Token=" + SanitizeTextField(account.Token), "区域=" + SanitizeTextField(account.Region), "等级=" + FormatNullable(account.Level), "金币=" + FormatNullable(account.Gold), "粉尘=" + FormatNullable(account.Dust), "门票=" + FormatNullable(account.ArenaTickets)));
		string text = string.Join(Environment.NewLine, values);
		if (accounts.Count > 0)
		{
			text += Environment.NewLine;
		}
		return new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetBytes(text);
	}

	private static byte[] CreateJson(IReadOnlyList<AccountInformationExportRow> accounts)
	{
		return JsonSerializer.SerializeToUtf8Bytes(accounts, new JsonSerializerOptions
		{
			WriteIndented = true,
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
		});
	}

	private static byte[] CreateXlsx(IReadOnlyList<AccountInformationExportRow> accounts)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (ZipArchive archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
		{
			WriteEntry(archive, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">\n  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>\n  <Default Extension=\"xml\" ContentType=\"application/xml\"/>\n  <Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>\n  <Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>\n  <Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>\n  <Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>\n  <Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/>\n</Types>");
			WriteEntry(archive, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>\n  <Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/>\n  <Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/>\n</Relationships>");
			WriteEntry(archive, "docProps/app.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\">\n  <Application>HsAuto</Application>\n</Properties>");
			WriteEntry(archive, "docProps/core.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n  <dc:creator>HsAuto</dc:creator>\n  <dc:title>账号信息导出</dc:title>\n</cp:coreProperties>");
			WriteEntry(archive, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">\n  <sheets><sheet name=\"账号信息\" sheetId=\"1\" r:id=\"rId1\"/></sheets>\n</workbook>");
			WriteEntry(archive, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>\n  <Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>\n</Relationships>");
			WriteEntry(archive, "xl/styles.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">\n  <fonts count=\"2\">\n    <font><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font>\n    <font><b/><color rgb=\"FFFFFFFF\"/><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font>\n  </fonts>\n  <fills count=\"3\">\n    <fill><patternFill patternType=\"none\"/></fill>\n    <fill><patternFill patternType=\"gray125\"/></fill>\n    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF2563EB\"/><bgColor indexed=\"64\"/></patternFill></fill>\n  </fills>\n  <borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>\n  <cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>\n  <cellXfs count=\"2\">\n    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"><alignment vertical=\"center\"/></xf>\n    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\"><alignment horizontal=\"center\" vertical=\"center\"/></xf>\n  </cellXfs>\n  <cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>\n</styleSheet>");
			WriteEntry(archive, "xl/worksheets/sheet1.xml", BuildWorksheet(accounts));
		}
		return memoryStream.ToArray();
	}

	private static string BuildWorksheet(IReadOnlyList<AccountInformationExportRow> accounts)
	{
		StringBuilder stringBuilder = new StringBuilder(8192);
		stringBuilder.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">\n  <sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>\n  <cols>\n    <col min=\"1\" max=\"1\" width=\"25\" customWidth=\"1\"/>\n    <col min=\"2\" max=\"2\" width=\"65\" customWidth=\"1\"/>\n    <col min=\"3\" max=\"3\" width=\"11\" customWidth=\"1\"/>\n    <col min=\"4\" max=\"7\" width=\"15\" customWidth=\"1\"/>\n  </cols>\n  <sheetData>");
		AppendRow(stringBuilder, 1, Headers, header: true);
		for (int i = 0; i < accounts.Count; i++)
		{
			AccountInformationExportRow accountInformationExportRow = accounts[i];
			AppendRow(stringBuilder, i + 2, new _003C_003Ez__ReadOnlyArray<string>(new string[7]
			{
				accountInformationExportRow.Account,
				accountInformationExportRow.Token,
				accountInformationExportRow.Region,
				FormatNullable(accountInformationExportRow.Level),
				FormatNullable(accountInformationExportRow.Gold),
				FormatNullable(accountInformationExportRow.Dust),
				FormatNullable(accountInformationExportRow.ArenaTickets)
			}), header: false);
		}
		int value = Math.Max(1, accounts.Count + 1);
		StringBuilder stringBuilder2 = stringBuilder;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(54, 1, stringBuilder2);
		handler.AppendLiteral("  </sheetData>\n  <autoFilter ref=\"A1:G");
		handler.AppendFormatted(value);
		handler.AppendLiteral("\"/>\n</worksheet>");
		stringBuilder2.Append(ref handler);
		return stringBuilder.ToString();
	}

	private static void AppendRow(StringBuilder builder, int rowNumber, IReadOnlyList<string> values, bool header)
	{
		StringBuilder stringBuilder = builder;
		StringBuilder stringBuilder2 = stringBuilder;
		StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(10, 1, stringBuilder);
		handler.AppendLiteral("<row r=\"");
		handler.AppendFormatted(rowNumber);
		handler.AppendLiteral("\">");
		stringBuilder2.Append(ref handler);
		for (int i = 0; i < values.Count; i++)
		{
			string value = ColumnName(i + 1) + rowNumber;
			string value2 = (header ? " s=\"1\"" : "");
			string value3 = SecurityElement.Escape(values[i] ?? "") ?? "";
			stringBuilder = builder;
			StringBuilder stringBuilder3 = stringBuilder;
			handler = new StringBuilder.AppendInterpolatedStringHandler(63, 3, stringBuilder);
			handler.AppendLiteral("<c r=\"");
			handler.AppendFormatted(value);
			handler.AppendLiteral("\" t=\"inlineStr\"");
			handler.AppendFormatted(value2);
			handler.AppendLiteral("><is><t xml:space=\"preserve\">");
			handler.AppendFormatted(value3);
			handler.AppendLiteral("</t></is></c>");
			stringBuilder3.Append(ref handler);
		}
		builder.Append("</row>");
	}

	private static string ColumnName(int number)
	{
		StringBuilder stringBuilder = new StringBuilder();
		while (number > 0)
		{
			number--;
			stringBuilder.Insert(0, (char)(65 + number % 26));
			number /= 26;
		}
		return stringBuilder.ToString();
	}

	private static string SanitizeTextField(string? value)
	{
		return (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
	}

	private static string FormatNullable<T>(T? value) where T : struct
	{
		return value?.ToString() ?? "";
	}

	private static void WriteEntry(ZipArchive archive, string path, string contents)
	{
		using StreamWriter streamWriter = new StreamWriter(archive.CreateEntry(path, CompressionLevel.Optimal).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		streamWriter.Write(contents);
	}
}
