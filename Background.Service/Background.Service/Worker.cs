using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Microsoft.Extensions.Hosting;

using Background.service.Models;
using Background.Service.Models;
using Microsoft.EntityFrameworkCore;



namespace Background.service;

public class Worker : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;

    public Worker(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var http = _httpClientFactory.CreateClient();

                var defs = await http.GetFromJsonAsync<List<Definition>>(
                    "https://localhost:7135/api/definitions/due",
                    stoppingToken
                ) ?? new List<Definition>();

                defs = defs
                    .Where(x => x.IsActive == 1)
                    .OrderBy(x => x.Id)
                    .ToList();

                Console.WriteLine($"\n--- DUE DEFINITIONS CHECK ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ---");

                if (defs.Count == 0)
                {
                    Console.WriteLine("Çalışacak definition yok.");
                }
                else
                {
                    foreach (var d in defs)
                    {
                        Console.WriteLine(
                            $"Id={d.Id} | {d.ServiceType} | {d.Name} | {d.Endpoint} | {d.MethodName} | Table={d.TableName}"
                        );
                    }

                    var tasks = new List<Task>();

                    foreach (var def in defs)
                    {
                        if (def.MainDefinitionId.HasValue)
                        {
                            tasks.Add(CallChainedService(defs, def, stoppingToken));
                        }
                        else
                        {
                            if (def.ServiceType == "REST")
                            {
                                tasks.Add(CallRestService(def, stoppingToken));
                            }
                            else if (def.ServiceType == "SOAP")
                            {
                                tasks.Add(CallSoapService(def, stoppingToken));
                            }
                        }
                    }

                    await Task.WhenAll(tasks);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Scheduler ERROR: {ex.Message}");
            }

            Console.WriteLine("1 dakika bekleniyor...");
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    private async Task CallRestService(Definition def, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        try
        {
            Console.WriteLine("REST çağrılıyor...");

            await MarkDefinitionStart(def.Id, ct);
            Console.WriteLine(">>> START verildi. DB'den IsProcessing kontrol et. Devam için 12 sn bekleniyor...");
            Thread.Sleep(12500);

            var responseText = await http.GetStringAsync(def.Endpoint, ct);

            Console.WriteLine($"{def.TableName} verisi WebService'e gönderiliyor...");

            var rows = ParseJsonRows(responseText);
            await PostDataToWebService(def.Id, def.TableName, rows, ct);

            Console.WriteLine($"REST OK → {def.TableName} yazıldı (DefId={def.Id})");

            await SendOperationAsync(
                def.Id,
                "REST_CALL",
                def.Endpoint,
                responseText,
                "SUCCESS",
                ct
            );

            await MarkDefinitionComplete(def.Id, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"REST ERROR (DefId={def.Id}) → {ex.Message}");
            await ResetDefinition(def.Id, ct);
        }
    }

    private async Task CallSoapService(Definition def, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        var soapAction = $"http://tempuri.org/{def.MethodName}";

        var envelope = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<soap:Envelope xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance""
               xmlns:xsd=""http://www.w3.org/2001/XMLSchema""
               xmlns:soap=""http://schemas.xmlsoap.org/soap/envelope/"">
  <soap:Body>
    <{def.MethodName} xmlns=""http://tempuri.org/"" />
  </soap:Body>
</soap:Envelope>";

        try
        {
            Console.WriteLine("SOAP çağrılıyor...");

            await MarkDefinitionStart(def.Id, ct);
            Console.WriteLine(">>> START verildi. DB'den IsProcessing kontrol et. Devam için 12 sn bekleniyor...");
            Thread.Sleep(12500);

            using var req = new HttpRequestMessage(HttpMethod.Post, def.Endpoint);
            req.Headers.Add("SOAPAction", soapAction);
            req.Content = new StringContent(envelope, Encoding.UTF8, "text/xml");

            var resp = await http.SendAsync(req, ct);
            var xml = await resp.Content.ReadAsStringAsync(ct);

            Console.WriteLine($"{def.TableName} verisi WebService'e gönderiliyor...");
            Console.WriteLine("SOAP XML alındı.");

            var rows = ParseXmlRows(xml);
            Console.WriteLine($"SOAP parse bitti. Satır sayısı = {rows.Count}");

            await PostDataToWebService(def.Id, def.TableName, rows, ct);
            Console.WriteLine("SOAP data POST bitti.");

            Console.WriteLine($"SOAP OK → {def.TableName} yazıldı (DefId={def.Id})");
            await MarkDefinitionComplete(def.Id, ct);
            await SendOperationAsync(
            def.Id,
            "SOAP_CALL",
            def.Endpoint,
            xml,
            "SUCCESS",
            ct
);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SOAP ERROR (DefId={def.Id})");
            await ResetDefinition(def.Id, ct);
        }
    }

    private static List<Dictionary<string, object?>> ParseJsonRows(string json)
    {
        var result = new List<Dictionary<string, object?>>();

        using var doc = JsonDocument.Parse(json);

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var row = new Dictionary<string, object?>();

                foreach (var col in item.EnumerateObject())
                {
                    if (col.Name.Equals("email", StringComparison.OrdinalIgnoreCase))
                        continue;

                    row[col.Name] = GetJsonValue(col.Value);
                }

                result.Add(row);
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var row = new Dictionary<string, object?>();

            foreach (var col in doc.RootElement.EnumerateObject())
            {
                if (col.Name.Equals("email", StringComparison.OrdinalIgnoreCase))
                    continue;

                row[col.Name] = GetJsonValue(col.Value);
            }

            result.Add(row);
        }

        return result;
    }

    private static object? GetJsonValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();

            case JsonValueKind.Number:
                if (value.TryGetInt32(out var intValue))
                    return intValue;

                if (value.TryGetInt64(out var longValue))
                    return longValue;

                if (value.TryGetDecimal(out var decimalValue))
                    return decimalValue;

                return value.ToString();

            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.GetBoolean();

            case JsonValueKind.Null:
                return null;

            default:
                return value.ToString();
        }
    }

    private static List<Dictionary<string, object?>> ParseXmlRows(string xml)
    {
        var result = new List<Dictionary<string, object?>>();

        var doc = XDocument.Parse(xml);

        var candidateNodes = doc.Descendants()
            .Where(x => x.Elements().Any() && x.Elements().All(e => !e.Elements().Any()))
            .ToList();

        foreach (var node in candidateNodes)
        {
            var row = new Dictionary<string, object?>();

            foreach (var child in node.Elements())
            {
                row[child.Name.LocalName] = ParseXmlValue(child.Value);
            }

            if (row.Count > 0)
            {
                result.Add(row);
            }
        }

        return result;
    }

    private static object? ParseXmlValue(string value)
    {
        if (int.TryParse(value, out var intValue))
            return intValue;

        if (decimal.TryParse(value, out var decimalValue))
            return decimalValue;

        if (bool.TryParse(value, out var boolValue))
            return boolValue;

        if (DateTime.TryParse(value, out var dateValue))
            return dateValue;

        return value;
    }

    private async Task PostDataToWebService(int definitionId, string tableName, List<Dictionary<string, object?>> rows, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        var payload = new
        {
            DefinitionId = definitionId,
            TableName = tableName,
            Rows = rows
        };

        var response = await http.PostAsJsonAsync("https://localhost:7135/api/data", payload, ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task MarkDefinitionComplete(int definitionId, CancellationToken ct)
    {
        await RetryAsync(async () =>
        {
            var http = _httpClientFactory.CreateClient();

            var url = $"https://localhost:7135/api/definitions/{definitionId}/complete";

            var response = await http.PutAsync(url, null, ct);

            response.EnsureSuccessStatusCode();
        },
        $"COMPLETE (DefId={definitionId})",
        ct);
    }
    private async Task MarkDefinitionStart(int definitionId, CancellationToken ct)
    {
        await RetryAsync(async () =>
        {
            var http = _httpClientFactory.CreateClient();

            var response = await http.PutAsync(
                $"https://localhost:7135/api/definitions/{definitionId}/start",
                null,
                ct);

            response.EnsureSuccessStatusCode();
        },
        $"START (DefId={definitionId})",
        ct);

        Console.WriteLine($"START OK → DefinitionId={definitionId}");
    }

    private async Task ResetDefinition(int definitionId, CancellationToken ct)
    {
        await RetryAsync(async () =>
        {
            var http = _httpClientFactory.CreateClient();

            var url = $"https://localhost:7135/api/definitions/{definitionId}/reset";

            var response = await http.PutAsync(url, null, ct);

            response.EnsureSuccessStatusCode();
        },
        $"RESET (DefId={definitionId})",
        ct);
    }

    private async Task SendOperationAsync(
    int definitionId,
    string operationName,
    string requestPayload,
    string responsePayload,
    string status,
    CancellationToken ct)
    {
        await RetryAsync(async () =>
        {
            var http = _httpClientFactory.CreateClient();

            var payload = new
            {
                DefinitionId = definitionId,
                OperationName = operationName,
                RequestPayload = requestPayload,
                ResponsePayload = responsePayload,
                Status = status
            };

            var response = await http.PostAsJsonAsync(
                "https://localhost:7135/api/operations",
                payload,
                ct
            );

            response.EnsureSuccessStatusCode();
        },
        $"OPERATION (DefId={definitionId})",
        ct);
    }


    private async Task RetryAsync(Func<Task> action, string operationName, CancellationToken ct)
    {
        int maxTry = 3;
        int delayMs = 500;

        for (int attempt = 1; attempt <= maxTry; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{operationName} ERROR → deneme {attempt}/{maxTry}: {ex.Message}");

                if (attempt == maxTry)
                {
                    throw;
                }

                await Task.Delay(delayMs, ct);
            }
        }
    }
    private async Task CallChainedService(List<Definition> defs, Definition childDef, CancellationToken ct)
    {
        Console.WriteLine($"CHAIN START → Child DefId={childDef.Id}, Main DefId={childDef.MainDefinitionId}");

        var allDefinitions = await GetAllDefinitions(ct);
        var chain = BuildDefinitionChain(allDefinitions, childDef);

        Console.WriteLine("CHAIN ORDER → " + string.Join(" -> ", chain.Select(x => x.Id)));

        string? carriedValue = null;

        for (int i = 0; i < chain.Count; i++)
        {
            var currentDef = chain[i];

            var responseText = await CallDefinitionAndGetValue(currentDef, carriedValue, ct);

            if (string.IsNullOrWhiteSpace(responseText))
            {
                Console.WriteLine($"CHAIN ERROR → Response boş. DefId={currentDef.Id}");
                await ResetDefinition(childDef.Id, ct);
                return;
            }

            if (!string.IsNullOrWhiteSpace(currentDef.ResponseArea))
            {
                carriedValue = ExtractValueFromJson(responseText, currentDef.ResponseArea);
            }

            if (i == chain.Count - 1)
            {
                await MarkDefinitionStart(currentDef.Id, ct);

                Console.WriteLine(">>> START verildi. DB'den IsProcessing kontrol et. Devam için 12 sn bekleniyor...");
                Thread.Sleep(12000);

                var rows = ParseJsonRows(responseText);

                Console.WriteLine($"{currentDef.TableName} verisi WebService'e gönderiliyor...");
                await PostDataToWebService(currentDef.Id, currentDef.TableName, rows, ct);

                Console.WriteLine($"CHAIN FINAL OK ␦ {currentDef.TableName} yazıldı (DefId={currentDef.Id})");

                await SendOperationAsync(
                    currentDef.Id,
                    "CHAIN_CALL",
                    currentDef.Endpoint,
                    responseText,
                    "SUCCESS",
                    ct
                );

                await MarkDefinitionComplete(currentDef.Id, ct);
            }
        }
    }
    private async Task<string?> CallMainDefinitionAndGetValue(Definition mainDef, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        try
        {
            Console.WriteLine($"MAIN DEF çağrılıyor... DefId={mainDef.Id}");

            string responseText = "";

            if (mainDef.ServiceType == "REST")
            {
                if (mainDef.MethodName?.ToUpper() == "POST")
                {
                    var content = new StringContent(
                        mainDef.RequestBody ?? "{}",
                        Encoding.UTF8,
                        "application/json");

                    var response = await http.PostAsync(mainDef.Endpoint, content, ct);
                    response.EnsureSuccessStatusCode();

                    responseText = await response.Content.ReadAsStringAsync(ct);
                }
                else
                {
                    responseText = await http.GetStringAsync(mainDef.Endpoint, ct);
                }
            }
            else
            {
                Console.WriteLine($"MAIN DEF ERROR → Şimdilik sadece REST main definition destekleniyor. DefId={mainDef.Id}");
                return null;
            }

            Console.WriteLine($"MAIN DEF OK → DefId={mainDef.Id}");

            return ExtractValueFromJson(responseText, mainDef.ResponseArea);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"MAIN DEF ERROR → DefId={mainDef.Id} | {ex.Message}");
            return null;
        }
    }

    private string? ExtractValueFromJson(string json, string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
            return null;

        using var doc = JsonDocument.Parse(json);

        if (doc.RootElement.TryGetProperty(fieldName, out var value))
        {
            return value.ToString();
        }

        return null;
    }

    private async Task CallRestServiceWithInjectedValue(Definition def, string injectedValue, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        try
        {
            Console.WriteLine($"CHAIN CHILD REST çağrılıyor... DefId={def.Id}");

            await MarkDefinitionStart(def.Id, ct);

            Console.WriteLine(">>> START verildi. DB'den IsProcessing kontrol et. Devam için 12 sn bekleniyor...");
            Thread.Sleep(12000);

            HttpMethod method = HttpMethod.Get;

            if (!string.IsNullOrWhiteSpace(def.MethodName))
            {
                method = def.MethodName.ToUpper() switch
                {
                    "POST" => HttpMethod.Post,
                    "GET" => HttpMethod.Get
                };
            }


            using var req = new HttpRequestMessage(method, def.Endpoint);

            if (method == HttpMethod.Post && !string.IsNullOrWhiteSpace(def.RequestBody))
            {
                req.Content = new StringContent(
                    def.RequestBody,
                    Encoding.UTF8,
                    "application/json"
                );
            }

            if (def.PassTo == "Header" && !string.IsNullOrWhiteSpace(def.PassKey))
            {
                if (def.PassKey == "Authorization")
                {
                    req.Headers.Add(def.PassKey, $"Bearer {injectedValue}");
                }
                else
                {
                    req.Headers.Add(def.PassKey, injectedValue);
                }
            }

            var resp = await http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();

            var responseText = await resp.Content.ReadAsStringAsync(ct);

            Console.WriteLine($"{def.TableName} verisi WebService'e gönderiliyor...");

            var rows = ParseJsonRows(responseText);
            await PostDataToWebService(def.Id, def.TableName, rows, ct);

            Console.WriteLine($"CHAIN CHILD REST OK ␦ {def.TableName} yazıldı (DefId={def.Id})");

            await SendOperationAsync(
                def.Id,
                "CHAIN_REST_CALL",
                def.Endpoint,
                responseText,
                "SUCCESS",
                ct
            );

            await MarkDefinitionComplete(def.Id, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"CHAIN CHILD REST ERROR (DefId={def.Id}) → {ex.Message}");
            await ResetDefinition(def.Id, ct);
        }
    }

    private async Task<List<Definition>> GetAllDefinitions(CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        var defs = await http.GetFromJsonAsync<List<Definition>>(
            "https://localhost:7135/api/definitions",
            ct);

        return defs ?? new List<Definition>();
    }

    private List<Definition> BuildDefinitionChain(List<Definition> allDefinitions, Definition targetDef)
    {
        var chain = new List<Definition>();
        var current = targetDef;

        while (current != null)
        {
            chain.Insert(0, current);

            if (!current.MainDefinitionId.HasValue)
                break;

            current = allDefinitions.FirstOrDefault(x => x.Id == current.MainDefinitionId.Value);

            if (current == null)
                break;
        }

        return chain;
    }

    private async Task<string?> CallDefinitionAndGetValue(Definition def, string? injectedValue, CancellationToken ct)
    {
        var http = _httpClientFactory.CreateClient();

        try
        {
            Console.WriteLine($"CHAIN STEP çağrılıyor... DefId={def.Id}");

            string responseText = "";

            if (def.ServiceType == "REST")
            {
                HttpMethod method = HttpMethod.Get;

                if (!string.IsNullOrWhiteSpace(def.MethodName))
                {
                    method = def.MethodName.ToUpper() switch
                    {
                        "POST" => HttpMethod.Post,
                        "PUT" => HttpMethod.Put,
                        "DELETE" => HttpMethod.Delete,
                        _ => HttpMethod.Get
                    };
                }

                using var req = new HttpRequestMessage(method, def.Endpoint);

                if (method == HttpMethod.Post && !string.IsNullOrWhiteSpace(def.RequestBody))
                {
                    req.Content = new StringContent(
                        def.RequestBody,
                        Encoding.UTF8,
                        "application/json"
                    );
                }

                if (!string.IsNullOrWhiteSpace(injectedValue)
                    && def.PassTo == "Header"
                    && !string.IsNullOrWhiteSpace(def.PassKey))
                {
                    if (def.PassKey == "Authorization")
                    {
                        req.Headers.Add(def.PassKey, $"Bearer {injectedValue}");
                    }
                    else
                    {
                        req.Headers.Add(def.PassKey, injectedValue);
                    }
                }

                var response = await http.SendAsync(req, ct);
                response.EnsureSuccessStatusCode();

                responseText = await response.Content.ReadAsStringAsync(ct);
            }
            else
            {
                Console.WriteLine($"CHAIN STEP ERROR → Şimdilik sadece REST destekleniyor. DefId={def.Id}");
                return null;
            }

            
            return responseText;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"CHAIN STEP ERROR → DefId={def.Id} | {ex.Message}");
            return null;
        }
    }
}