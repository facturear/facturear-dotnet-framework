// Pruebas del SDK. Corren contra test/mock_server.py o la URL de FACTUREAR_TEST_BASE_URL y no emiten nada.
//   Tests.exe          todas
//   Tests.exe --real   un GET al endpoint público de facture.ar, para probar TLS y el certificado
#if NET5_0_OR_GREATER
#pragma warning disable
#endif
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using Facturear;

public static class Program
{
    public static int Main(string[] args)
    {
        // Coma decimal, como en Argentina
        Thread.CurrentThread.CurrentCulture = new CultureInfo("es-AR");
        Console.WriteLine(".NET {0}, {1} bits, TLS {2}, {3}", Environment.Version, IntPtr.Size * 8, (int)ServicePointManager.SecurityProtocol, 1.5);
        if (args.Length > 0 && args[0] == "--real") return Real();

        int failed = 0, passed = 0;
        MethodInfo[] cases = typeof(Cases).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        foreach (MethodInfo test in cases)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            try
            {
                test.Invoke(null, null);
                passed++;
                Console.WriteLine("ok     {0} ({1} ms)", test.Name, elapsed.ElapsedMilliseconds);
            }
            catch (TargetInvocationException e)
            {
                failed++;
                Console.WriteLine("FALLA  {0}\n{1}", test.Name, e.InnerException);
            }
        }
        Console.WriteLine("{0} bien, {1} mal", passed, failed);
        return failed == 0 ? 0 : 1;
    }

    private static int Real()
    {
        try
        {
            JsonValue answer = new FacturearClient("test_sk_ci").Request("GET", "/api/v1/sandbox").Json();
            Console.WriteLine("https://www.facture.ar/api/v1/sandbox: {0}. TLS {1}", answer["environment"], (int)ServicePointManager.SecurityProtocol);
            return answer["environment"].ToString() == "homologation" ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            return 1;
        }
    }
}

public static class Cases
{
    private const string Queued = "{\"status\":\"processing\",\"batchId\":\"bat_1\"}";
    private static readonly string BaseUrl = Environment.GetEnvironmentVariable("FACTUREAR_TEST_BASE_URL") ?? "http://127.0.0.1:8765";
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(10);
    private static readonly FacturearClient Api = Client(BaseUrl, 3);

    private static FacturearClient Client(string baseUrl, int maxRetries, string apiKey = "test_sk_mock", double timeoutSeconds = 30)
    {
        return new FacturearClient(new FacturearOptions { ApiKey = apiKey, BaseUrl = baseUrl, MaxRetries = maxRetries, Timeout = TimeSpan.FromSeconds(timeoutSeconds) });
    }

    // ------------------------------------------------------------ Contra el mock

    public static void EmiteYEsperaElCae()
    {
        Invoice invoice = Api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 15000, Description = "Clase de guitarra" }, poll: Poll);
        Check.Equal("success", invoice.Status);
        Cae cae = FacturearClient.CaeOf(invoice);
        Check.Equal("75123456789012 20270110", cae.Code + " " + cae.ExpiresAt);
        Check.Equal(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero), invoice.CreatedAt.Value);
        Check.Equal("20111111112", invoice.Cuit["number"].ToString());
        Invoice again = Api.Invoices.Get(invoice.Id);
        Check.Equal(invoice.VoucherNumber, again.VoucherNumber);
        Check.Equal(invoice.FeCabResp.ToJson(), again.FeCabResp.ToJson());
        Check.Equal(null, FacturearClient.CaeOf(new Invoice()));
    }

    public static void LaMismaClaveNoDuplicaLaFactura()
    {
        string key = Guid.NewGuid().ToString();
        Queued first = Api.Invoices.Create(new CreateInvoice { ImpTotal = 100 }, key);
        // Con otra escala el importe es el mismo, y el pedido también
        Queued second = Api.Invoices.Create(new CreateInvoice { ImpTotal = 100.00m }, key);
        Check.Equal(first.BatchId, second.BatchId);
        Check.Equal("False True " + key, first.Replayed + " " + second.Replayed + " " + second.IdempotencyKey);
        var error = Check.Throws<ApiException>(() => Api.Invoices.Create(new CreateInvoice { ImpTotal = 200 }, key));
        Check.Equal("422 IDEMPOTENCY_KEY_REUSED " + key, error.Status + " " + error.Code + " " + error.IdempotencyKey);
    }

    public static void ReintentaUn503Un429YUnCorteSinDuplicar()
    {
        Check.Equal(false, Api.Invoices.Create(new CreateInvoice { ImpTotal = 1, Description = "flaky" }).Replayed);
        Check.Equal(false, Api.Invoices.Create(new CreateInvoice { ImpTotal = 1, Description = "rate" }).Replayed);
        // La primera vez se encoló y se cortó la conexión: el reintento recibe esa misma respuesta
        Check.Equal(true, Api.Invoices.Create(new CreateInvoice { ImpTotal = 1, Description = "drop" }).Replayed);
    }

    public static void SinReintentosUnCorteAvisaConLaClaveUsada()
    {
        string key = "pedido-" + Guid.NewGuid();
        var error = Check.Throws<ConnectionException>(() => Client(BaseUrl, 0).Invoices.Create(new CreateInvoice { ImpTotal = 1, Description = "drop" }, key));
        Check.Equal(key, error.IdempotencyKey);
        Check.True(error.InnerException != null);
    }

    public static void UnRechazoDeArcaTraeElMotivo()
    {
        var error = Check.Throws<InvoiceRejectedException>(() => Api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 1, Description = "reject" }, poll: Poll));
        Check.True(error.Messages[0].StartsWith("10016"));
        Check.True(error.Message.StartsWith("10016"));
        Check.Equal("error", error.Item.Status);
    }

    public static void ElMotivoPuedeSerTextoOLista()
    {
        Check.Equal("uno", Reasons("{\"errorMessages\":\"uno\",\"error\":\"otro\"}"));
        Check.Equal("uno|{\"code\":1}", Reasons("{\"errorMessages\":[\"uno\",{\"code\":1}]}"));
        Check.Equal("otro", Reasons("{\"errorMessages\":null,\"error\":\"otro\"}"));
        Check.Equal("otro", Reasons("{\"errorMessages\":[],\"error\":\"otro\"}"));
        Check.Equal("", Reasons("null"));
        Check.Equal("", Reasons("\"texto\""));
        Check.Equal(0, FacturearClient.ErrorMessagesOf(new BatchItem()).Count);
    }

    private static string Reasons(string responseBody)
    {
        return string.Join("|", new List<string>(FacturearClient.ErrorMessagesOf(new BatchItem { ResponseBody = JsonValue.Parse(responseBody) })).ToArray());
    }

    public static void SiElLoteNoTerminaAvisaCualEs()
    {
        var error = Check.Throws<BatchTimeoutException>(
            () => Api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 1, Description = "stuck" }, wait: TimeSpan.FromMilliseconds(30), poll: Poll));
        Check.True(error.BatchId.StartsWith("bat_"));
        Check.True(error.Message.Contains("no emitas la factura de nuevo"));
        // El acento prueba que el compilador leyó bien el fuente
        Check.True(error.Message.Contains("no termin\u00F3 a tiempo"), error.Message);
    }

    public static void ElRechazoYLaEsperaAgotadaTraenLaClave()
    {
        foreach (string description in new[] { "reject", "stuck" })
        {
            string key = Guid.NewGuid().ToString();
            var error = Check.Throws<FacturearException>(
                () => Api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 1, Description = description }, key, TimeSpan.FromMilliseconds(500), Poll));
            Check.Equal(key, error.IdempotencyKey);
        }
    }

    public static void LosErroresDeLaApiTraenCodigoYQueHacer()
    {
        var plan = Check.Throws<ApiException>(() => Api.Invoices.Create(new CreateInvoice { ImpTotal = 1, Description = "plan" }));
        Check.Equal("403 PLAN_REQUIRED https://www.facture.ar/app/planes", plan.Status + " " + plan.Code + " " + plan.Body["upgradeUrl"]);
        Check.Equal("Revis\u00E1 el pedido.", plan.Resolution);
        var invalid = Check.Throws<ApiException>(() => Api.Invoices.Create(new CreateInvoice { ImpTotal = 0 }));
        Check.Equal("400 1 impTotal", invalid.Status + " " + invalid.Details.Count + " " + invalid.Details[0]["path"][0]);
        var unauthorized = Check.Throws<ApiException>(() => Client(BaseUrl, 3, "mala").Invoices.List());
        Check.Equal("401 unauthorized", unauthorized.Status + " " + unauthorized.Code);
    }

    public static void LotesCrearAgregarEsperarYReintentar()
    {
        Queued queued = Api.Invoices.CreateBatch(new[] { new CreateInvoice { ImpTotal = 10 }, new CreateInvoice { ImpTotal = 20, Description = "reject" } });
        Check.Equal("True 2", queued.Batch + " " + queued.Count);
        Api.Batches.Add(queued.BatchId, new[] { new CreateInvoice { ImpTotal = 30 } });
        Batch batch = Api.Batches.Wait(queued.BatchId, poll: Poll);
        Check.Equal("completed_with_errors 2 1", batch.Status + " " + batch.SuccessfulItems + " " + batch.FailedItems);
        BatchItem failed = new List<BatchItem>(batch.Items).Find(item => item.Status == "error");
        Check.Equal("pending", Api.Batches.RetryItem(batch.Id, failed.Id).NewStatus);
        Check.Equal("completed", Api.Batches.Wait(batch.Id, poll: Poll).Status);
        Check.Equal(1, Api.Batches.List(limit: 1).Batches.Count);
    }

    public static void ListarPdfXmlMailYAnular()
    {
        // El receptor es único para que otra corrida contra el mismo mock no cambie el resultado
        string receptor = "Ana \u00D1and\u00FA " + Guid.NewGuid();
        Invoice invoice = Api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 500, ClientName = receptor }, poll: Poll);
        Check.Equal(receptor, invoice.FeCAEReq["clientName"].ToString());
        InvoicePage page = Api.Invoices.List(new ListInvoicesParams { Receptor = receptor, Limit = 5, Status = "success" });
        Check.Equal(invoice.Id, page.Invoices[0].Id);
        Check.Equal("5 1", page.Pagination.Limit + " " + page.Pagination.TotalCount);
        Check.Equal("%PDF-", Encoding.ASCII.GetString(Api.Invoices.Pdf(invoice.Id), 0, 5));
        Check.True(Api.Invoices.Xml(invoice.Id).Contains("FECAESolicitarResponse"));
        Check.Equal("ana@example.com", Api.Invoices.Email(invoice.Id, new[] { "ana@example.com" }).To[0]);
        Check.Equal(InvoiceType.NotaCreditoC, Api.Invoices.VoidAndWait(invoice.Id, poll: Poll).InvoiceType);
        var error = Check.Throws<ApiException>(() => Api.Invoices.Void(invoice.Id));
        Check.Equal(409, error.Status);
        Check.True(error.Body.Contains("creditNoteId"));
    }

    public static void MandaTodosLosCampos()
    {
        var full = new CreateInvoice
        {
            ImpTotal = 12100.10m, Cuit = "20111111112", CuitId = "c1", Description = "Venta", DocTipo = DocType.Cuit, DocNro = 20123456789, CondicionIVAReceptorId = 1,
            ClientName = "Juan P\u00E9rez", ClientAddress = "Calle 1", CondicionVenta = "contado", EmailTo = new[] { "ana@example.com" }, InvoiceType = InvoiceType.FacturaB,
            PtoVta = 3, Concepto = 3, CbteFch = "20261228", FchServDesde = "20261201", FchServHasta = "20261231", FchVtoPago = "20270110", MonId = "PES", MonCotiz = 1,
            Export = new ExportData
            {
                Country = 212, CountryCuit = 55000002126, ClientAddress = "1 Main St", Kind = 2, TaxId = "12-3", Language = 2, PaymentDate = "20270110",
                PaymentTerms = "30 d\u00EDas", Incoterms = "FOB", IncotermsDetail = "Buenos Aires", Permit = "N", PaidInSameCurrency = true, CommercialNotes = "Nada",
            },
            ImpNeto = 10000.10m, ImpIVA = 2100, ImpTrib = 0, ImpTotConc = 0, ImpOpEx = 0,
            Iva = new[] { new Iva { Id = IvaRate.Iva21, BaseImp = 10000.10m, Importe = 2100 } },
            Tributos = new[] { new Tributo { Id = 7, Desc = "Percepci\u00F3n IIBB", BaseImp = 10000, Alic = 3.5m, Importe = 350 } },
            Opcionales = new[] { new Opcional { Id = "2101", Valor = "0000003100000000000001" } },
            Compradores = new[] { new Comprador { DocTipo = 80, DocNro = 20123456789, Porcentaje = 100 } },
            PeriodoAsoc = new PeriodoAsoc { FchDesde = "20261201", FchHasta = "20261231" },
            Actividades = new[] { new Actividad { Id = 620100 } },
            Items = new[] { new InvoiceLine { Description = "Clase", Quantity = 0.1m, UnitPrice = 100000, Discount = 0, IvaRate = 21, Subtotal = 10000 } },
            CbtesAsoc = new[] { new CbteAsoc { Tipo = 6, PtoVta = 3, Nro = 12, Cuit = "20111111112", CbteFch = "20261201" } },
        };
        // El mock rechaza cualquier campo que no conozca y devuelve lo que recibió
        JsonValue sent = Api.Invoices.CreateAndWait(full, poll: Poll).FeCAEReq;
        Check.Equal(34, sent.Count);
        Check.Equal(20123456789, sent["docNro"].ToInt64());
        Check.Equal(12100.10m, sent["impTotal"].ToDecimal());
        Check.Equal("{\"id\":7,\"desc\":\"Percepci\u00F3n IIBB\",\"baseImp\":10000,\"alic\":3.5,\"importe\":350}", sent["tributos"][0].ToJson());
        Check.Equal(13, sent["export"].Count);
        Check.Equal(true, sent["export"]["paidInSameCurrency"].ToBoolean());
        Check.Equal(5, sent["cbtesAsoc"][0].Count);
        Check.Equal(6, sent["items"][0].Count);
        Check.Equal("{\"fchDesde\":\"20261201\",\"fchHasta\":\"20261231\"}", sent["periodoAsoc"].ToJson());
    }

    public static void WebhooksAdministrar()
    {
        const string Url = "https://example.com/facturear";
        string[] events = { WebhookEvent.InvoiceCompleted };
        Check.Equal("TEST_KEY_READ_ONLY", Check.Throws<ApiException>(() => Api.Webhooks.Create(Url, events)).Code);
        FacturearClient production = Client(BaseUrl, 3, "prod_sk_mock");
        Webhook created = production.Webhooks.Create(Url, events, new Dictionary<string, string> { { "X-Origen", "facturear" } });
        Check.Equal("whsec_mock invoice.completed facturear", created.Secret + " " + created.Events[0] + " " + created.Headers["X-Origen"]);
        Webhook updated = production.Webhooks.Update(created.Id, new WebhookUpdate { IsActive = false, ClearHeaders = true });
        Check.True(!updated.IsActive && updated.Headers == null && updated.Url == Url);
        Check.True(new List<Webhook>(production.Webhooks.List()).Exists(item => item.Id == created.Id));
        Check.Equal(true, production.Webhooks.Delete(created.Id));
    }

    // -------------------------------------------------------------- Sin servidor

    public static void WebhooksVerificarLaFirma()
    {
        const string Body = "{\"id\":\"evt_1\",\"event\":\"invoice.completed\",\"nota\":\"\u00F1\"}";
        const string V1 = "2f31fa4796029b784fe9935a545ef51042e48ecc01c8635cd97ccb195532bbfa";
        const string Signature = "t=1700000000,v1=" + V1;
        DateTimeOffset now = At(1700000100);
        Check.Equal("evt_1", FacturearClient.VerifyWebhook(Body, Signature, "whsec_test", now: now).Id);
        Check.Equal("evt_1", FacturearClient.VerifyWebhook(Encoding.UTF8.GetBytes(Body), Signature, "whsec_test", now: now).Id);
        Check.Equal("\u00F1", FacturearClient.VerifyWebhook(Body, "t=1700000000,v1=00,v1=" + V1, "whsec_test", now: now).Extra["nota"].ToString());
        Check.Equal("evt_1", FacturearClient.VerifyWebhook(Body, Signature, "whsec_test", TimeSpan.Zero).Id);
        // Justo en el límite, para los dos lados
        Check.Equal("evt_1", FacturearClient.VerifyWebhook(Body, Signature, "whsec_test", now: At(1700000300)).Id);
        Check.Equal("evt_1", FacturearClient.VerifyWebhook(Body, Signature, "whsec_test", now: At(1699999700)).Id);

        Rejected(Body + " ", Signature, "whsec_test", 1700000100);
        Rejected(Body, Signature, "whsec_otro", 1700000100);
        Rejected(Body, Signature, "", 1700000100);
        Rejected(Body, Signature, "whsec_test", 1700000301);
        Rejected(Body, Signature, "whsec_test", 1699999699);
        foreach (string bad in new[] { null, "", "t=1700000000", "v1=00", "t=x,v1=zz" }) Rejected(Body, bad, "whsec_test", 1700000100);
    }

    private static DateTimeOffset At(long unixSeconds)
    {
        return new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(unixSeconds);
    }

    private static void Rejected(string body, string signature, string secret, long now)
    {
        Check.Throws<WebhookSignatureException>(() => FacturearClient.VerifyWebhook(body, signature, secret, now: At(now)));
    }

    public static void SinClaveOConClaveInvalidaAvisa()
    {
        string previous = Environment.GetEnvironmentVariable("FACTUREAR_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("FACTUREAR_API_KEY", null);
            foreach (string empty in new[] { null, "", " \r\n" })
            {
                Check.True(Check.Throws<FacturearException>(() => new FacturearClient(empty)).Message.Contains("https://www.facture.ar/app/api-keys"));
            }
            Environment.SetEnvironmentVariable("FACTUREAR_API_KEY", "test_sk_mock");
            new FacturearClient();
        }
        finally
        {
            Environment.SetEnvironmentVariable("FACTUREAR_API_KEY", previous);
        }
        Check.True(!Check.Throws<FacturearException>(() => new FacturearClient("test_sk_\nmala")).ToString().Contains("mala"));
        Check.True(!Api.ToString().Contains("test_sk_mock"));
    }

    public static void ElJsonSeLeeBien()
    {
        JsonValue json = JsonValue.Parse("\uFEFF {\"a\" : [1, -2.50, 1e3, true, null, \"\\u00f1\\ud83d\\ude00\\n\\/\"], \"b\":{\"c\":{}}, \"n\": 20111111112, \"vacia\":[] }\r\n");
        JsonValue a = json["a"];
        Check.Equal(6, a.Count);
        Check.Equal("1 -2.50 1e3 true  \u00F1\uD83D\uDE00\n/", a[0] + " " + a[1] + " " + a[2] + " " + a[3] + " " + a[4] + " " + a[5]);
        Check.Equal(1000L, a[2].ToInt64());
        Check.Equal(-2.5m, a[1].ToDecimal());
        Check.Equal(20111111112L, json["n"].ToInt64());
        Check.Equal("a,b,n,vacia", string.Join(",", new List<string>(json.Names).ToArray()));
        // Lo que no está no rompe
        Check.True(json["x"]["y"][3]["z"].IsNull && a[99].IsNull && a["b"].IsNull && json[0].IsNull);
        Check.Equal("", json["x"].ToString());
        Check.True(json.Contains("vacia") && !json.Contains("x"));
        Check.Equal("{\"c\":{}}", json["b"].ToString());
        Check.Equal("[]", json["vacia"].ToJson());
        Check.Throws<FormatException>(() => a[1].ToInt64());
        Check.Throws<FormatException>(() => a[5].ToDecimal());
        Check.Throws<FormatException>(() => a[0].ToBoolean());

        string[] bad =
        {
            "", " ", "{", "[1,]", "{\"a\":1,}", "{\"a\" 1}", "{a:1}", "01", "1.", ".5", "+1", "-", "1e", "nul", "True", "NaN", "'a'", "\"a", "\"\\x\"", "\"\\u12g4\"",
            "\"\\u12\"", "\"a\nb\"", "1 2", "[1}", "\0", "[]\0", "<html>", new string('[', 100000),
        };
        foreach (string text in bad) Check.Throws<FormatException>(() => JsonValue.Parse(text));
    }

    public static void SumaTls12SinSacarLosQueEstaban()
    {
        Check.Equal(3072 | 240, TlsAfter(240, true));
        Check.Equal(3072 | 192, TlsAfter(192, false));
        // Ya estaba, o lo pone Windows: no se toca
        Check.Equal(3072, TlsAfter(3072, true));
        Check.Equal(0, TlsAfter(0, true));
        // "Lo que diga Windows" en Windows 7 no incluye TLS 1.2
        Check.Equal(3072 | 768 | 192, TlsAfter(0, false));

        Action<int> unsupported = delegate { throw new NotSupportedException("The requested security protocol is not supported."); };
        var error = (FacturearException)Check.Throws<TargetInvocationException>(() => EnableTls(192, true, unsupported)).InnerException;
        Check.True(error.Message.Contains("TLS 1.2") && error.Message.Contains(Environment.Version.Major < 4 ? "actualizaciones" : ".NET Framework 4.5"));
        Check.True(error.InnerException is NotSupportedException);
    }

    private static int TlsAfter(int current, bool systemEnablesTls12)
    {
        int result = current;
        EnableTls(current, systemEnablesTls12, delegate(int value) { result = value; });
        return result;
    }

    private static void EnableTls(int current, bool systemEnablesTls12, Action<int> apply)
    {
        typeof(FacturearClient).Assembly.GetType("Facturear.Tls")
            .GetMethod("Enable", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(int), typeof(bool), typeof(Action<int>) }, null)
            .Invoke(null, new object[] { current, systemEnablesTls12, apply });
    }

    /// <summary>VB no distingue mayúsculas y tiene más palabras reservadas que C#. Después de un punto las acepta todas.</summary>
    public static void LaSuperficiePublicaEsComodaDesdeVisualBasic()
    {
        const string Reserved = " addhandler alias and as boolean byref byte byval call case catch char class const continue date decimal declare default delegate dim do double each " +
            "else end enum erase error event exit false finally for friend function get global goto handles if implements imports in inherits integer interface is let lib like long " +
            "loop me mod module mustinherit namespace narrowing new next not nothing object of on operator option optional or out overloads paramarray partial private property " +
            "protected public raiseevent readonly redim rem resume return select set shadows shared short single static step stop string structure sub then throw to true try " +
            "using variant wend when while widening with withevents writeonly xor ";
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Type type in typeof(FacturearClient).Assembly.GetTypes())
        {
            if (!type.IsPublic || type.Namespace != "Facturear") continue;
            Check.True(!types.ContainsKey(type.Name), type.Name);
            types.Add(type.Name, type.Name);
            Check.True(!Reserved.Contains(" " + type.Name.ToLowerInvariant() + " "), type.Name);
            var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (MemberInfo member in type.GetMembers())
            {
                string known;
                if (!members.TryGetValue(member.Name, out known)) members.Add(member.Name, member.Name);
                Check.True(known == null || known == member.Name, type.Name + "." + member.Name);
                var method = member as MethodBase;
                if (method == null) continue;
                foreach (ParameterInfo parameter in method.GetParameters())
                {
                    Check.True(!Reserved.Contains(" " + parameter.Name.ToLowerInvariant() + " "), type.Name + "." + member.Name + "(" + parameter.Name + ")");
                }
            }
        }
        Check.True(types.Count > 30);
    }

    // ------------------------------------------- Contra un servidor que contesta lo que le digan

    public static void ElJsonNoDependeDeLaConfiguracionRegional()
    {
        CultureInfo original = Thread.CurrentThread.CurrentCulture;
        using (var server = new Server(request => Answer(200, "{\"batchId\":\"bat_1\",\"count\":1}")))
        {
            FacturearClient client = Client(server.Url, 0);
            try
            {
                foreach (string culture in new[] { "es-AR", "en-US", "tr-TR" })
                {
                    Thread.CurrentThread.CurrentCulture = new CultureInfo(culture);
                    var invoice = new CreateInvoice { ImpTotal = 0.1m + 0.2m, DocNro = 20111111112, ImpNeto = 1210.50m, ImpIVA = 12100, MonCotiz = 1234567.891m, ClientName = "Ana \u00D1and\u00FA \"\\\n" };
                    invoice.Extra["campoNuevo"] = "s\u00ED";
                    invoice.Extra["doble"] = 0.1 + 0.2;
                    invoice.Extra["grande"] = 9999999999999.99m;
                    invoice.Extra["lista"] = new object[] { 1.5, 2L, true, null, JsonValue.Parse("{\"x\":1.10}") };
                    invoice.Extra["mapa"] = new System.Collections.Hashtable { { "a", 1.5f } };
                    client.Invoices.Create(invoice);
                    Check.Equal(
                        "{\"impTotal\":0.3,\"docNro\":20111111112,\"clientName\":\"Ana \u00D1and\u00FA \\\"\\\\\\u000a\",\"monCotiz\":1234567.891,\"impNeto\":1210.5,\"impIVA\":12100," +
                        "\"campoNuevo\":\"s\u00ED\",\"doble\":0.3,\"grande\":9999999999999.99,\"lista\":[1.5,2,true,null,{\"x\":1.10}],\"mapa\":{\"a\":1.5}}",
                        Body(server.Last));
                    client.Request("patch", "/api/prueba", new Dictionary<string, object> { { "n", 1.5m }, { "si", true }, { "nada", null }, { "t", "a&b \u00F1" } });
                    Check.True(server.Last.StartsWith("PATCH /api/prueba?n=1.5&si=true&t=a%26b%20%C3%B1 HTTP/1.1\r\n"), server.Last);
                }
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = original;
            }
            Check.Throws<FacturearException>(() => client.Request("PUT", "/", body: new Dictionary<string, object> { { "fecha", DateTime.Now } }));
            Check.Throws<FacturearException>(() => client.Request("PUT", "/", body: double.NaN));
        }
    }

    public static void MandaLosHeadersQueVan()
    {
        using (var server = new Server(request => Answer(200, request.StartsWith("GET") ? "[]" : Queued)))
        {
            FacturearClient client = Client(server.Url, 0, " test_sk_mock\n");
            client.Invoices.Create(new CreateInvoice { ImpTotal = 1 }, "pedido-1");
            Has(server.Last, "x-api-key: test_sk_mock", "Accept: application/json", "User-Agent: facturear-dotnet-legacy/0.1.0", "Content-Type: application/json", "Idempotency-Key: pedido-1", "Content-Length: 14");
            Check.True(server.Last.IndexOf("\r\nExpect:", StringComparison.OrdinalIgnoreCase) < 0, server.Last);
            client.Invoices.Void("inv_1", "pedido-2");
            Has(server.Last, "Idempotency-Key: pedido-2", "Content-Length: 0");
            Check.True(server.Last.IndexOf("\r\nContent-Type:", StringComparison.OrdinalIgnoreCase) < 0, server.Last);
            client.Webhooks.List();
            Check.True(server.Last.StartsWith("GET /api/webhooks HTTP/1.1\r\n"));
            Check.True(server.Last.IndexOf("\r\nIdempotency-Key:", StringComparison.OrdinalIgnoreCase) < 0, server.Last);
        }
    }

    private static void Has(string request, params string[] headers)
    {
        foreach (string header in headers) Check.True(request.IndexOf("\r\n" + header + "\r\n", StringComparison.OrdinalIgnoreCase) > 0, header + "\n" + request);
    }

    public static void UnaClaveDeIdempotenciaInvalidaNoLlegaAMandarse()
    {
        using (var server = new Server(request => Answer(200, Queued)))
        {
            foreach (string key in new[] { "", " ", "\u00F1", "a\nb", new string('x', 256) })
            {
                Check.Throws<FacturearException>(() => Client(server.Url, 3).Invoices.Create(new CreateInvoice { ImpTotal = 1 }, key));
            }
            foreach (string id in new[] { null, "", " ", "a/b", "a\\b", "..", "." }) Check.Throws<FacturearException>(() => Client(server.Url, 3).Invoices.Get(id));
            Check.Equal(0, server.Count);
            Client(server.Url, 3).Invoices.Create(new CreateInvoice { ImpTotal = 1 }, new string('x', 255));
            Check.Throws<ApiException>(() => Client(server.Url, 0).Invoices.Get("a b%2F?\u00F1"));
            Check.True(server.Last.StartsWith("GET /api/invoices/a%20b%252F%3F%C3%B1 HTTP/1.1\r\n"), server.Last);
        }
    }

    public static void NoSigueRedireccionesYToleraErroresSinJson()
    {
        foreach (int status in new[] { 301, 302, 303, 307, 308 })
        {
            using (var server = new Server(request => Answer(status, "<html>", "Location: /otro\r\n")))
            {
                var error = Check.Throws<ApiException>(() => Client(server.Url, 3).Invoices.Create(new CreateInvoice { ImpTotal = 1 }, "k"));
                Check.Equal(status + " http_" + status + " HTTP " + status + " k 1", error.Status + " " + error.Code + " " + error.Message + " " + error.IdempotencyKey + " " + server.Count);
            }
        }
        using (var server = new Server(request => Answer(502, "")))
        {
            var error = Check.Throws<ApiException>(() => Client(server.Url, 0).Invoices.List());
            Check.Equal("http_502", error.Code);
            Check.True(error.Body.IsNull && error.Resolution == null && error.Details.IsNull);
        }
    }

    public static void UnPostSinClaveNoSeReintenta()
    {
        using (var server = new Server(request => Answer(503, "{}")))
        {
            Check.Throws<ApiException>(() => Client(server.Url, 3).Invoices.Email("inv_1", new[] { "ana@example.com" }));
            Check.Throws<ApiException>(() => Client(server.Url, 3).Request("post", "/api/invoices/inv_1/email"));
            Check.Equal(2, server.Count);
        }
        using (var server = new Server(request => Answer(429, "{}")))
        {
            Check.Throws<ApiException>(() => Client(server.Url, 3).Invoices.List());
            Check.Equal(1, server.Count);
        }
    }

    /// <summary>HttpWebRequest puede repetir solo un pedido si se corta una conexión que ya se usó.</summary>
    public static void NetNoRepiteUnPostPorSuCuenta()
    {
        using (var server = new Server(request => request.StartsWith("GET") ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n[]" : null))
        {
            FacturearClient client = Client(server.Url, 3);
            client.Webhooks.List();
            Check.Throws<ConnectionException>(() => client.Batches.RetryItem("bat_1", "job_1"));
            Check.Equal(2, server.Count);
            client.Webhooks.List();
            Check.Throws<ConnectionException>(() => client.Invoices.Email("inv_1", new[] { "ana@example.com" }));
            Check.Equal(4, server.Count);
            // En una conexión nueva
            Check.Throws<ConnectionException>(() => client.Batches.RetryItem("bat_1", "job_1"));
            Check.Equal(5, server.Count);
        }
    }

    public static void Un409EnCursoSeReintentaConLaMismaClave()
    {
        int calls = 0;
        using (var server = new Server(request => ++calls == 1 ? Answer(409, "{\"code\":\"IDEMPOTENCY_KEY_IN_PROGRESS\"}", "Retry-After: 0\r\n") : Answer(200, Queued)))
        {
            Queued queued = Client(server.Url, 1).Invoices.Create(new CreateInvoice { ImpTotal = 1 });
            Check.Equal("bat_1", queued.BatchId);
            Check.Equal(2, server.Count);
            foreach (string request in server.Requests) Has(request, "Idempotency-Key: " + queued.IdempotencyKey);
            Check.Equal(Body(server.Requests[0]), Body(server.Requests[1]));
        }
    }

    public static void SiFallaElSeguimientoElErrorTraeLaClave()
    {
        foreach (string failure in new[] { null, Answer(500, "no es JSON"), Answer(200, "<html>"), Answer(200, "[]"), Answer(200, "{}"), Answer(200, "{\"id\":\"bat_1\",\"status\":\"completed\"}") })
        {
            using (var server = new Server(request => request.StartsWith("POST") ? Answer(200, Queued) : failure))
            {
                FacturearClient client = Client(server.Url, 0);
                Check.Equal("pedido-7", Check.Throws<FacturearException>(() => client.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 1 }, "pedido-7")).IdempotencyKey);
                // Con una clave generada por el SDK, la única forma de conocerla es el error
                string key = Check.Throws<FacturearException>(() => client.Invoices.VoidAndWait("inv_1")).IdempotencyKey;
                Has(Array.Find(server.Requests, request => request.StartsWith("POST /api/invoices/inv_1/credit-note ")), "Idempotency-Key: " + key);
            }
        }
        // También si lo que falla es el último pedido, el que trae la factura
        const string Done = "{\"id\":\"bat_1\",\"status\":\"completed\",\"items\":[{\"id\":\"job_1\",\"status\":\"completed\",\"responseBody\":{\"invoiceId\":\"inv_1\"}}]}";
        using (var server = new Server(request => request.StartsWith("POST") ? Answer(200, Queued) : request.Contains("/batches/") ? Answer(200, Done) : Answer(404, "{\"code\":\"not_found\"}")))
        {
            var error = Check.Throws<ApiException>(() => Client(server.Url, 0).Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 1 }, "pedido-7"));
            Check.Equal("not_found pedido-7", error.Code + " " + error.IdempotencyKey);
        }
    }

    public static void UnaRespuestaQueNoEsLaEsperadaTraeLaClave()
    {
        foreach (string body in new[] { "<html>", "", "null", "[]", "\"bat_1\"", "{}", "{\"batchId\":null}" })
        {
            using (var server = new Server(request => Answer(200, body)))
            {
                var error = Check.Throws<ApiException>(() => Client(server.Url, 3).Invoices.Create(new CreateInvoice { ImpTotal = 1 }, "pedido-1"));
                Check.Equal("200 http_200 pedido-1 1", error.Status + " " + error.Code + " " + error.IdempotencyKey + " " + server.Count);
            }
        }
        using (var server = new Server(request => Answer(200, "{}"))) Check.Throws<ApiException>(() => Client(server.Url, 0).Webhooks.List());
    }

    public static void LosCamposNuevosODeOtroTipoNoRompen()
    {
        using (var server = new Server(request => Answer(200, "{\"id\":\"inv_1\",\"status\":\"success\",\"amount\":\"1210.50\",\"voucherNumber\":{\"raro\":1},\"cae\":\"751\",\"ptoVta\":null}")))
        {
            Invoice invoice = Client(server.Url, 0).Invoices.Get("inv_1");
            Check.Equal(1210.5m, invoice.Amount);
            Check.Equal(null, invoice.VoucherNumber);
            Check.Equal("{\"voucherNumber\":{\"raro\":1},\"cae\":\"751\"}", invoice.Extra.ToJson());
        }
    }

    public static void UnErrorDeMasDe64KbLlegaEntero()
    {
        var details = new StringBuilder("[");
        for (int i = 0; i < 2000; i++) details.Append(i == 0 ? "" : ",").Append("{\"path\":[").Append(i).Append(",\"impTotal\"],\"message\":\"Tiene que ser mayor a 0\"}");
        using (var server = new Server(request => Answer(400, "{\"details\":" + details + "],\"code\":\"invalid_request\"}")))
        {
            var error = Check.Throws<ApiException>(() => Client(server.Url, 0).Invoices.Create(new CreateInvoice { ImpTotal = 0 }));
            Check.Equal("invalid_request 2000", error.Code + " " + error.Details.Count);
        }
    }

    public static void ElTiempoMaximoIncluyeElCuerpo()
    {
        // Un byte cada 100 ms: ninguna lectura tarda, pero la respuesta no termina nunca
        var slow = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\n");
        for (int i = 0; i < 100; i++) slow.Append(Server.Pause).Append('1');
        foreach (string answer in new[] { slow.ToString(), slow.ToString().Replace("200 OK", "500 Error"), "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n{", Server.Pause.ToString() })
        {
            using (var server = new Server(request => answer))
            {
                Stopwatch elapsed = Stopwatch.StartNew();
                var error = Check.Throws<ConnectionException>(() => Client(server.Url, 0, timeoutSeconds: 0.5).Invoices.Get("inv_1"));
                Check.True(elapsed.ElapsedMilliseconds < 3000, elapsed.ElapsedMilliseconds + " ms");
                Check.True(error.Message.EndsWith("en 0.5 segundos"), error.Message);
            }
        }
    }

    public static void UnaRespuestaCortadaNoSeDaPorBuena()
    {
        const string Cut = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 100\r\n\r\n%PDF-1.4";
        const string CutChunk = "HTTP/1.1 200 OK\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n8\r\n%PDF-1.4\r\n";
        foreach (string cut in new[] { Cut, CutChunk })
        {
            using (var server = new Server(request => cut)) Check.Throws<ConnectionException>(() => Client(server.Url, 0).Invoices.Pdf("inv_1"));
        }
        int calls = 0;
        using (var server = new Server(request => ++calls == 1 ? Cut : Answer(200, "%PDF-1.4 entero")))
        {
            Check.Equal("%PDF-1.4 entero", Encoding.ASCII.GetString(Client(server.Url, 1).Invoices.Pdf("inv_1")));
        }
    }

    public static void PermiteMasDeDosConexionesALaVez()
    {
        const int Total = 6;
        int waiting = 0;
        using (var all = new ManualResetEvent(false))
        using (var server = new Server(request =>
        {
            // Contesta recién cuando llegaron todos
            if (Interlocked.Increment(ref waiting) == Total) all.Set();
            return all.WaitOne(5000) ? Answer(200, "[]") : Answer(500, "");
        }))
        {
            FacturearClient client = Client(server.Url, 0);
            int failed = 0;
            var threads = new List<Thread>();
            for (int i = 0; i < Total; i++)
            {
                threads.Add(new Thread(() =>
                {
                    try { client.Webhooks.List(); }
                    catch (FacturearException) { Interlocked.Increment(ref failed); }
                }));
            }
            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());
            Check.Equal(0, failed);
        }
    }

    public static void UnCertificadoQueNoEsDeConfianzaCortaLaConexion()
    {
        string pfx = Environment.GetEnvironmentVariable("FACTUREAR_TEST_PFX");
        if (string.IsNullOrEmpty(pfx))
        {
            Console.WriteLine("       sin FACTUREAR_TEST_PFX: se saltea");
            return;
        }
        int before = (int)ServicePointManager.SecurityProtocol;
        using (var server = new Server(request => Answer(200, "[]"), new X509Certificate2(pfx, "prueba")))
        {
            var error = Check.Throws<ConnectionException>(() => Client(server.Url, 0).Webhooks.List());
            // La clave no llegó a salir
            Check.Equal(0, server.Count);
            Console.WriteLine("       " + error.Message + " " + ((WebException)error.InnerException).Status);
            // .NET actual no distingue este caso de otros problemas de conexión
            if (Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.Version.Major <= 4) Check.True(error.Message.Contains("certificado"));
        }
        int after = (int)ServicePointManager.SecurityProtocol;
        Check.True(before == 0 ? after == 0 : after == (before | 3072), before + " -> " + after);
    }

    public static void NingunErrorMuestraLaApiKey()
    {
        var errors = new List<Exception>();
        foreach (string answer in new[] { null, Answer(302, ""), Answer(400, "{}"), Answer(200, "<html>") })
        {
            using (var server = new Server(request => answer)) errors.Add(Check.Throws<FacturearException>(() => Client(server.Url, 0).Invoices.Create(new CreateInvoice { ImpTotal = 1 })));
        }
        errors.Add(Check.Throws<ConnectionException>(() => Client("http://127.0.0.1:1", 0).Invoices.List()));
        foreach (Exception error in errors) Check.True(!error.ToString().Contains("test_sk_mock"), error.GetType().Name);
    }

    private static string Answer(int status, string body, string headers = "")
    {
        return "HTTP/1.1 " + status + " x\r\n" + headers + "Connection: close\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n\r\n" + body;
    }

    private static string Body(string request)
    {
        return request.Substring(request.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);
    }
}

public static class Check
{
    public static void Equal(object expected, object actual)
    {
        if (!Equals(expected, actual)) throw new Exception("Se esperaba <" + expected + "> y vino <" + actual + ">");
    }

    public static void True(bool condition, string detail = "")
    {
        if (!condition) throw new Exception("No se cumple. " + detail);
    }

    public static T Throws<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T expected)
        {
            return expected;
        }
        throw new Exception("Se esperaba " + typeof(T).Name + " y no hubo error");
    }
}

/// <summary>Un servidor para lo que el mock no cubre: contesta el texto tal cual, o corta la conexión si es null.</summary>
public sealed class Server : IDisposable
{
    /// <summary>En una respuesta, espera 100 ms antes de seguir.</summary>
    public const char Pause = '\v';

    private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _clients = new List<TcpClient>();
    private readonly List<string> _requests = new List<string>();
    private readonly Func<string, string> _answer;
    private readonly X509Certificate2 _certificate;

    public Server(Func<string, string> answer, X509Certificate2 certificate = null)
    {
        _answer = answer;
        _certificate = certificate;
        _listener.Start();
        Url = (certificate == null ? "http" : "https") + "://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        Start(Accept);
    }

    public string Url { get; private set; }

    public string[] Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public int Count
    {
        get { return Requests.Length; }
    }

    public string Last
    {
        get { return Requests[Count - 1]; }
    }

    public void Dispose()
    {
        _listener.Stop();
        lock (_clients) _clients.ForEach(client => client.Close());
    }

    private static void Start(ThreadStart work)
    {
        new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                // Cortar la conexión es parte de las pruebas
                if (!(e is IOException || e is SocketException || e is InvalidOperationException || e is AuthenticationException)) Console.WriteLine("Servidor: " + e);
            }
        }) { IsBackground = true }.Start();
    }

    private void Accept()
    {
        while (true)
        {
            TcpClient client = _listener.AcceptTcpClient();
            lock (_clients) _clients.Add(client);
            Start(() => Serve(client));
        }
    }

    private void Serve(TcpClient client)
    {
        using (client)
        {
            Stream stream = client.GetStream();
            if (_certificate != null)
            {
                var secure = new SslStream(stream);
                secure.AuthenticateAsServer(_certificate, false, (SslProtocols)3072, false);
                stream = secure;
            }
            var buffer = new byte[65536];
            while (true)
            {
                var request = new MemoryStream();
                while (!Complete(request.ToArray()))
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read == 0) return;
                    request.Write(buffer, 0, read);
                }
                string text = Encoding.UTF8.GetString(request.ToArray());
                lock (_requests) _requests.Add(text);
                string answer = _answer(text);
                if (answer == null) return;
                foreach (string part in answer.Split(Pause))
                {
                    if (part != answer) Thread.Sleep(100);
                    byte[] bytes = Encoding.UTF8.GetBytes(part);
                    stream.Write(bytes, 0, bytes.Length);
                }
                if (answer.Contains("Connection: close")) return;
            }
        }
    }

    private static bool Complete(byte[] request)
    {
        // Latin-1 para contar bytes, no caracteres
        string text = Encoding.GetEncoding(28591).GetString(request);
        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0) return false;
        foreach (string line in text.Substring(0, end).Split('\n'))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) return text.Length - end - 4 >= int.Parse(line.Substring(15), CultureInfo.InvariantCulture);
        }
        return true;
    }
}
