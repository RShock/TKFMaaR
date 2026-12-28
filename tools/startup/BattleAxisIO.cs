#if TKFM_BATTLE_ASSIST
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

internal static class BattleAxisIO
{
    // Set the trusted HTTPS origin when the sharing host has been deployed.
    private static readonly string Origin = "";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 * 1024
    };

    internal static void Register()
    {
        var domain = AppDomain.CurrentDomain;
        domain.SetData("TKFMaa.Axis.Online", Origin.Length > 0);
        domain.SetData("TKFMaa.Axis.Request", new Func<string, string, string, string, Task<string>>(Request));
        domain.SetData("TKFMaa.Axis.Files", new Func<string, string, string>(Transfer));
        domain.SetData("TKFMaa.Axis.NewKey", new Func<string>(() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()));
    }

    private static async Task<string> Request(string verb, string route, string token, string body)
    {
        if (Origin.Length == 0) throw new InvalidOperationException("分享服务尚未配置，仍可使用本地轴和 CSV。");
        var uri = new Uri(Origin.TrimEnd('/') + "/api/tkfmaa/" + route);
        if (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback) throw new InvalidOperationException("分享服务需要 HTTPS。");
        using var request = new HttpRequestMessage(new HttpMethod(verb), uri);
        if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (!string.IsNullOrEmpty(body)) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Client.SendAsync(request).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string reason = $"分享请求失败（{(int)response.StatusCode}）";
            try
            {
                if (JsonNode.Parse(text)?["detail"] is JsonValue value && value.TryGetValue<string>(out var message))
                    reason = message;
            }
            catch (System.Text.Json.JsonException) { }
            throw new InvalidOperationException(reason);
        }
        return text;
    }

    private const string Header = "回合,指令,名称,简介,起始回合,敌人数,初始目标,每回合重置,重复末行,默认动作";

    private static string Transfer(string path, string payload)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!string.IsNullOrEmpty(payload))
        {
            if (ext != ".csv") throw new InvalidDataException("请选择 CSV 文件。");
            var axis = JsonNode.Parse(payload)!;
            var options = axis["options"]!;
            var fields = new[] { axis["title"], axis["description"], options["first"], options["enemies"], options["target"],
                options["reset"], options["repeat"], options["fallback"] };
            string meta = string.Join(",", fields.Select(value => Quote(value?.ToString() ?? "")));
            using var writer = new StreamWriter(path, false, new UTF8Encoding(true));
            writer.WriteLine(Header);
            int index = 0;
            foreach (var line in axis["turns"]!.ToString().Split('\n'))
                writer.WriteLine($"{++index},{Quote(line)},{(index == 1 ? meta : ",,,,,,,")}");
            return "";
        }
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("导入文件不能超过 4 MB。");
        var result = new JsonObject { ["title"] = Path.GetFileNameWithoutExtension(path), ["description"] = "" };
        var turns = new List<string>();
        if (ext == ".xlsx") turns.AddRange(ReadWorkbook(path));
        else if (ext == ".txt") turns.AddRange(File.ReadAllLines(path, new UTF8Encoding(false, true)));
        else if (ext == ".csv")
        {
            var rows = ReadRows(File.ReadAllText(path, new UTF8Encoding(false, true))).ToList();
            bool numbered = rows.Count > 0 && rows[0].Length >= 2 && rows[0][0] == "回合" && rows[0][1] == "指令";
            bool own = numbered && string.Join(",", rows[0]) == Header;
            if (own && rows.Count > 1 && rows[1].Length >= 10)
            {
                var first = rows[1];
                result["title"] = Unquote(first[2]);
                result["description"] = Unquote(first[3]);
                result["options"] = new JsonObject
                {
                    ["first"] = int.Parse(first[4]), ["enemies"] = int.Parse(first[5]), ["target"] = int.Parse(first[6]),
                    ["reset"] = bool.Parse(first[7]), ["repeat"] = bool.Parse(first[8]), ["fallback"] = first[9]
                };
            }
            if (numbered || (rows.Count > 0 && rows[0][0] == "指令")) rows.RemoveAt(0);
            foreach (var row in rows)
            {
                string line = string.Join(",", row.Skip(numbered ? 1 : 0).Take(own ? 1 : row.Length));
                turns.Add(own ? Unquote(line) : line);
            }
        }
        else throw new InvalidDataException("支持 CSV、TXT 和 XLSX 文件。");
        string text = string.Join("\n", turns).TrimEnd();
        if (text.Length is 0 or > 20000) throw new InvalidDataException("指令为空或超过 20000 字。");
        result["turns"] = text;
        return result.ToJsonString();
    }

    private static string Quote(string value)
    {
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '\'') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static string Unquote(string value) => value.StartsWith('\'') ? value[1..] : value;

    private static IEnumerable<string[]> ReadRows(string source)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        source = source.ReplaceLineEndings("\n");
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '"' && quoted && i + 1 < source.Length && source[i + 1] == '"') { field.Append(c); i++; }
            else if (c == '"' && (quoted || field.Length == 0)) quoted = !quoted;
            else if (!quoted && (c == ',' || c == '\n'))
            {
                row.Add(field.ToString());
                field.Clear();
                if (c == '\n') { yield return row.ToArray(); row.Clear(); }
            }
            else field.Append(c);
        }
        if (quoted) throw new InvalidDataException("CSV 引号未闭合。");
        if (row.Count != 0 || field.Length != 0) { row.Add(field.ToString()); yield return row.ToArray(); }
    }

    private static IEnumerable<string> ReadWorkbook(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        XDocument Read(string name)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("Excel 缺少工作表。");
            using var stream = entry.Open();
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 });
            return XDocument.Load(xml);
        }
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        string Text(XElement element) => string.Concat(element.Descendants(ns + "t").Select(t => t.Value));
        var strings = archive.GetEntry("xl/sharedStrings.xml") == null ? Array.Empty<string>() :
            Read("xl/sharedStrings.xml").Descendants(ns + "si").Select(Text).ToArray();
        var book = Read("xl/workbook.xml");
        int active = (int?)book.Descendants(ns + "workbookView").FirstOrDefault()?.Attribute("activeTab") ?? 0;
        var sheet = book.Descendants(ns + "sheet").ElementAt(active);
        string id = (string)sheet.Attribute(rel + "id")!;
        var link = Read("xl/_rels/workbook.xml.rels").Root!.Elements().First(item => (string?)item.Attribute("Id") == id);
        string target = (string)link.Attribute("Target")!;
        var data = Read(target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target);
        int next = 1;
        foreach (var cell in data.Descendants(ns + "c"))
        {
            var address = (string?)cell.Attribute("r");
            if (address == null || !address.StartsWith('A') || !int.TryParse(address[1..], out int row)) continue;
            if (row > 20000) throw new InvalidDataException("Excel 回合数过多。");
            while (next < row) { yield return ""; next++; }
            var value = cell.Element(ns + "v")?.Value ?? "";
            yield return (string?)cell.Attribute("t") switch
            {
                "s" => strings[int.Parse(value)], "inlineStr" => Text(cell), _ => value
            };
            next = row + 1;
        }
    }
}
#endif
