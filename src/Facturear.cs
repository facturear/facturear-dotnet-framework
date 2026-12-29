// SDK de facture.ar para .NET Framework: https://github.com/facturear/facturear-dotnet-framework
// Es un solo archivo, sin dependencias. Compila con C# 4 (Visual Studio 2010) o más nuevo. Licencia MIT.
#if NET5_0_OR_GREATER
// Quien migre a .NET actual puede dejar este archivo como está: HttpWebRequest avisa que es viejo, pero sigue andando
#pragma warning disable
#endif
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Facturear
{
    // ---------------------------------------------------------------- Cliente

    public sealed class FacturearOptions
    {
        public FacturearOptions()
        {
            BaseUrl = "https://www.facture.ar";
            Timeout = TimeSpan.FromSeconds(30);
            MaxRetries = 3;
        }

        /// <summary>Por defecto, la variable de entorno FACTUREAR_API_KEY.</summary>
        public string ApiKey { get; set; }

        public string BaseUrl { get; set; }

        /// <summary>Tiempo máximo de cada pedido, con la respuesta entera. Por defecto, 30 segundos.</summary>
        public TimeSpan Timeout { get; set; }

        /// <summary>Reintentos ante cortes, 5xx y 429. Por defecto, 3.</summary>
        public int MaxRetries { get; set; }
    }

    /// <summary>La respuesta de <see cref="FacturearClient.Request"/>.</summary>
    public sealed class ApiResponse
    {
        internal ApiResponse(int status, WebHeaderCollection headers, byte[] data)
        {
            Status = status;
            Headers = headers;
            Data = data;
        }

        public int Status { get; private set; }

        public WebHeaderCollection Headers { get; private set; }

        public byte[] Data { get; private set; }

        /// <summary>El cuerpo, leído como JSON.</summary>
        /// <exception cref="FormatException">Si no es JSON.</exception>
        public JsonValue Json()
        {
            return JsonValue.Parse(Encoding.UTF8.GetString(Data));
        }
    }

    /// <summary>
    /// Cliente de la API de facture.ar. La clave define el entorno: <c>test_sk_</c> prueba, <c>prod_sk_</c> emite de verdad.
    /// Se puede compartir entre hilos.
    /// </summary>
    public sealed class FacturearClient
    {
        public const string Version = "0.1.0";
        private const double MaxWaitSeconds = 60;
        private const int MinConnections = 20;
        private static readonly Random Jitter = new Random();

        private readonly string _apiKey;
        private readonly string _baseUrl;
        private readonly TimeSpan _timeout;
        private readonly int _maxRetries;

        /// <summary>Lee la clave de la variable de entorno FACTUREAR_API_KEY.</summary>
        public FacturearClient()
            : this(new FacturearOptions())
        {
        }

        public FacturearClient(string apiKey)
            : this(new FacturearOptions { ApiKey = apiKey })
        {
        }

        public FacturearClient(FacturearOptions options)
        {
            if (options == null) throw new ArgumentNullException("options");
            string apiKey = (options.ApiKey ?? Environment.GetEnvironmentVariable("FACTUREAR_API_KEY") ?? "").Trim();
            if (apiKey.Length == 0)
            {
                throw new FacturearException("Falta la API key. Creala en https://www.facture.ar/app/api-keys y pasala en ApiKey o en FACTUREAR_API_KEY.");
            }
            if (!IsPrintableAscii(apiKey)) throw new FacturearException("La API key tiene caracteres inválidos. Copiala de nuevo de https://www.facture.ar/app/api-keys.");
            _apiKey = apiKey;
            _baseUrl = options.BaseUrl.TrimEnd('/');
            _timeout = options.Timeout;
            _maxRetries = options.MaxRetries;
            Invoices = new Invoices(this);
            Batches = new Batches(this);
            Webhooks = new Webhooks(this);
        }

        public Invoices Invoices { get; private set; }

        public Batches Batches { get; private set; }

        public Webhooks Webhooks { get; private set; }

        /// <summary>El CAE y su vencimiento, o null si ARCA no la autorizó.</summary>
        public static Cae CaeOf(Invoice invoice)
        {
            JsonValue detail = invoice.FeCabResp["FeDetResp"]["FECAEDetResponse"];
            if (detail.IsArray) detail = detail[0];
            string code = detail["CAE"].ToString();
            return code.Length == 0 ? null : new Cae(code, detail["CAEFchVto"].ToString());
        }

        /// <summary>Por qué falló un ítem de un lote.</summary>
        public static IList<string> ErrorMessagesOf(BatchItem item)
        {
            JsonValue reason = item.ResponseBody["errorMessages"];
            if (reason.IsNull || (reason.IsArray && reason.Count == 0)) reason = item.ResponseBody["error"];
            var messages = new List<string>();
            if (reason.IsArray)
            {
                foreach (JsonValue entry in reason) messages.Add(entry.Text ?? "null");
            }
            else if (reason.ToString().Length > 0)
            {
                messages.Add(reason.ToString());
            }
            return messages;
        }

        /// <summary>Verifica el header <c>Facturear-Signature</c> y devuelve el aviso.</summary>
        /// <param name="rawBody">El cuerpo tal como llegó, antes de convertirlo de JSON.</param>
        /// <param name="signature">El header <c>Facturear-Signature</c>.</param>
        /// <param name="secret">El secreto del webhook (whsec_...).</param>
        /// <param name="tolerance">Antigüedad máxima del aviso. <see cref="TimeSpan.Zero"/> la ignora. Por defecto, 5 minutos.</param>
        /// <param name="now">La hora actual, para pruebas.</param>
        /// <exception cref="WebhookSignatureException">Si la firma falta, no coincide o es vieja.</exception>
        public static WebhookPayload VerifyWebhook(byte[] rawBody, string signature, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null)
        {
            return WebhookSignature.Verify(rawBody, signature, secret, tolerance ?? TimeSpan.FromSeconds(300), now ?? DateTimeOffset.UtcNow);
        }

        /// <summary>Verifica el header <c>Facturear-Signature</c> y devuelve el aviso. Si podés, pasá los bytes que llegaron.</summary>
        /// <param name="rawBody">El cuerpo tal como llegó, antes de convertirlo de JSON.</param>
        /// <param name="signature">El header <c>Facturear-Signature</c>.</param>
        /// <param name="secret">El secreto del webhook (whsec_...).</param>
        /// <param name="tolerance">Antigüedad máxima del aviso. <see cref="TimeSpan.Zero"/> la ignora. Por defecto, 5 minutos.</param>
        /// <param name="now">La hora actual, para pruebas.</param>
        /// <exception cref="WebhookSignatureException">Si la firma falta, no coincide o es vieja.</exception>
        public static WebhookPayload VerifyWebhook(string rawBody, string signature, string secret, TimeSpan? tolerance = null, DateTimeOffset? now = null)
        {
            return VerifyWebhook(Encoding.UTF8.GetBytes(rawBody), signature, secret, tolerance, now);
        }

        /// <summary>
        /// Un pedido a la API, con reintentos. Sirve para operaciones que el SDK todavía no cubre.
        /// Un POST sin <paramref name="idempotencyKey"/> no se reintenta ante un corte o un 5xx.
        /// </summary>
        /// <param name="method">GET, POST, PUT, PATCH o DELETE.</param>
        /// <param name="path">La ruta, por ejemplo <c>/api/invoices</c>.</param>
        /// <param name="query">Parámetros de la URL. Los que son null no se mandan.</param>
        /// <param name="body">Lo que va como JSON: diccionarios, listas, textos, números y las clases del SDK.</param>
        /// <param name="idempotencyKey">La clave de idempotencia, si la operación la acepta.</param>
        /// <param name="accept">El tipo de respuesta.</param>
        public ApiResponse Request(
            string method,
            string path,
            IDictionary<string, object> query = null,
            object body = null,
            string idempotencyKey = null,
            string accept = "application/json")
        {
            if (idempotencyKey != null && (idempotencyKey.Trim().Length == 0 || idempotencyKey.Length > 255 || !IsPrintableAscii(idempotencyKey)))
            {
                throw new FacturearException("La clave de idempotencia tiene que tener entre 1 y 255 caracteres ASCII imprimibles");
            }
            method = method.ToUpperInvariant();
            var uri = new Uri(_baseUrl + path + QueryString(query));
            byte[] json = body == null ? null : Encoding.UTF8.GetBytes(JsonText.Write(body));
            // Un POST sin clave podría repetir la operación: ese no se reintenta ante un corte o un 5xx
            bool repeatable = method != "POST" || idempotencyKey != null;
            if (uri.Scheme == Uri.UriSchemeHttps) Tls.Enable();

            for (int attempt = 0; ; attempt++)
            {
                bool last = attempt >= _maxRetries;
                ApiResponse response;
                try
                {
                    response = Send(method, uri, json, idempotencyKey, accept);
                }
                catch (ConnectionException)
                {
                    if (last || !repeatable) throw;
                    Thread.Sleep(Backoff(attempt));
                    continue;
                }
                if (response.Status >= 200 && response.Status < 300) return response;

                JsonValue problem = ParseProblem(response);
                string code = problem["code"].Text ?? "http_" + response.Status;
                double? retryAfter = Seconds(response.Headers["Retry-After"]);
                bool retry = (response.Status == 429 && retryAfter != null)
                    || (response.Status == 409 && code == "IDEMPOTENCY_KEY_IN_PROGRESS")
                    || (response.Status >= 500 && repeatable);
                if (last || !retry)
                {
                    string message = problem["detail"].Text ?? problem["message"].Text ?? problem["error"].Text ?? "HTTP " + response.Status;
                    throw new ApiException(response.Status, code, message, problem, idempotencyKey);
                }
                Thread.Sleep(retryAfter != null ? TimeSpan.FromSeconds(Math.Min(retryAfter.Value, MaxWaitSeconds)) : Backoff(attempt));
            }
        }

        internal T Call<T>(string method, string path, IDictionary<string, object> query, object body)
            where T : ApiObject, new()
        {
            return Decode<T>(Request(method, path, query, body), null, ApiObject.Read<T>);
        }

        internal IList<T> CallList<T>(string method, string path)
            where T : ApiObject, new()
        {
            return Decode<IList<T>>(Request(method, path), null, ApiObject.ReadList<T>);
        }

        internal T Queue<T>(string method, string path, object body, string idempotencyKey)
            where T : Queued, new()
        {
            string key = idempotencyKey ?? Guid.NewGuid().ToString();
            ApiResponse response = Request(method, path, null, body, key);
            T queued = Decode<T>(response, key, ApiObject.Read<T>);
            queued.IdempotencyKey = key;
            queued.Replayed = response.Headers["Idempotent-Replayed"] == "true";
            return queued;
        }

        /// <summary>Un id dentro de la ruta.</summary>
        internal static string Segment(string id)
        {
            if (id == null || id.Trim().Length == 0) throw new FacturearException("Falta el id");
            // Antes de .NET 4.5, Uri convierte %2F en una barra y el pedido iría a otra ruta
            if (id.IndexOfAny(new[] { '/', '\\' }) >= 0 || id.Trim('.').Length == 0) throw new FacturearException("El id \"" + id + "\" no es válido");
            return Uri.EscapeDataString(id);
        }

        private ApiResponse Send(string method, Uri uri, byte[] json, string idempotencyKey, string accept)
        {
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = method;
            request.Accept = accept;
            request.UserAgent = "facturear-dotnet-legacy/" + Version;
            request.Headers["x-api-key"] = _apiKey;
            if (idempotencyKey != null) request.Headers["Idempotency-Key"] = idempotencyKey;
            // Sin redirecciones: la clave no puede terminar en otro servidor
            request.AllowAutoRedirect = false;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.ServicePoint.Expect100Continue = false;
            // El límite de .NET es de 2 conexiones por servidor. Si el programa puso uno más alto, queda ese
            if (request.ServicePoint.ConnectionLimit < MinConnections) request.ServicePoint.ConnectionLimit = MinConnections;
            // Un error largo (500 facturas con problemas) pasa los 64 KB que .NET guarda, y el JSON quedaría cortado
            if (HttpWebRequest.DefaultMaximumErrorResponseLength == 64) HttpWebRequest.DefaultMaximumErrorResponseLength = 8192;

            var limit = (int)_timeout.TotalMilliseconds;
            request.Timeout = limit;
            request.ReadWriteTimeout = limit;
            Stopwatch elapsed = Stopwatch.StartNew();
            bool aborted = false;
            Func<bool> isExpired = delegate { return aborted || (limit >= 0 && elapsed.ElapsedMilliseconds >= limit); };
            // Timeout y ReadWriteTimeout valen para cada paso: el tiempo total lo corta el Timer
            using (new Timer(delegate { aborted = true; request.Abort(); }, null, limit, Timeout.Infinite))
            {
                try
                {
                    if (json != null)
                    {
                        request.ContentType = "application/json";
                        request.ContentLength = json.Length;
                        using (Stream stream = request.GetRequestStream()) stream.Write(json, 0, json.Length);
                    }
                    else if (method != "GET" && method != "HEAD")
                    {
                        // Sin esto, .NET repite por su cuenta un POST vacío si se corta la conexión
                        request.ContentLength = 0;
                    }
                    using (HttpWebResponse response = GetResponse(request))
                    {
                        var status = (int)response.StatusCode;
                        long length = response.ContentLength;
                        byte[] data = ReadAll(response, isExpired);
                        if (status < 300 && length > data.Length) throw new IOException("La respuesta llegó cortada");
                        return new ApiResponse(status, response.Headers, data);
                    }
                }
                catch (Exception cause)
                {
                    bool expired = isExpired();
                    // Al abortar, .NET puede tirar otras excepciones además de estas dos
                    if (!expired && !(cause is WebException) && !(cause is IOException)) throw;
                    throw new ConnectionException(Explain(uri.Authority, cause as WebException, expired), idempotencyKey, cause);
                }
            }
        }

        /// <summary>HttpWebRequest tira una excepción ante un 4xx o 5xx: acá es una respuesta más.</summary>
        private static HttpWebResponse GetResponse(HttpWebRequest request)
        {
            try
            {
                return (HttpWebResponse)request.GetResponse();
            }
            catch (WebException e)
            {
                var response = e.Response as HttpWebResponse;
                if (response == null) throw;
                return response;
            }
        }

        private static byte[] ReadAll(HttpWebResponse response, Func<bool> isExpired)
        {
            using (Stream stream = response.GetResponseStream())
            using (var data = new MemoryStream())
            {
                if (stream == null) return new byte[0];
                var buffer = new byte[16384];
                while (true)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    // Abort puede dejar la respuesta por la mitad sin avisar
                    if (isExpired()) throw new IOException("Se acabó el tiempo");
                    if (read == 0) return data.ToArray();
                    data.Write(buffer, 0, read);
                }
            }
        }

        private string Explain(string host, WebException cause, bool expired)
        {
            string message = "No hubo respuesta de " + host;
            if (expired || (cause != null && cause.Status == WebExceptionStatus.Timeout)) return message + " en " + _timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " segundos";
            if (cause == null) return message;
            if (cause.Status == WebExceptionStatus.TrustFailure)
            {
                return message + ": Windows no confía en su certificado. Revisá la fecha del equipo e instalá las actualizaciones de Windows.";
            }
            if (cause.Status == WebExceptionStatus.SecureChannelFailure)
            {
                return message + ": falló la conexión segura. Hace falta TLS 1.2, que está desde Windows 7 SP1, con las actualizaciones de Windows instaladas.";
            }
            return message;
        }

        private static T Decode<T>(ApiResponse response, string idempotencyKey, Func<JsonValue, T> read)
        {
            try
            {
                return read(response.Json());
            }
            catch (FormatException cause)
            {
                throw new ApiException(response.Status, "http_" + response.Status, "La respuesta de la API no es el JSON esperado", JsonValue.Null, idempotencyKey, cause);
            }
        }

        private static JsonValue ParseProblem(ApiResponse response)
        {
            try
            {
                JsonValue problem = response.Json();
                return problem.IsObject ? problem : JsonValue.Null;
            }
            catch (FormatException)
            {
                return JsonValue.Null;
            }
        }

        private static string QueryString(IDictionary<string, object> query)
        {
            var text = new StringBuilder();
            if (query == null) return "";
            foreach (KeyValuePair<string, object> pair in query)
            {
                if (pair.Value == null) continue;
                text.Append(text.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(pair.Key)).Append('=');
                text.Append(Uri.EscapeDataString(pair.Value as string ?? JsonText.Write(pair.Value)));
            }
            return text.ToString();
        }

        private static bool IsPrintableAscii(string value)
        {
            foreach (char c in value)
            {
                if (c < ' ' || c > '~') return false;
            }
            return true;
        }

        private static double? Seconds(string value)
        {
            double seconds;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) && seconds >= 0 ? seconds : (double?)null;
        }

        private static TimeSpan Backoff(int attempt)
        {
            double random;
            lock (Jitter) random = Jitter.NextDouble();
            return TimeSpan.FromSeconds(Math.Min(0.5 * Math.Pow(2, attempt), 8) * (0.75 + random / 2));
        }
    }

    /// <summary>facture.ar pide TLS 1.2 y .NET Framework no lo activa solo hasta la versión 4.7.</summary>
    internal static class Tls
    {
        // SecurityProtocolType.Tls12 no tiene nombre en .NET 4.0
        private const int Tls12 = 3072;
        private const int Tls11 = 768;
        private const int Tls10 = 192;

        public static void Enable()
        {
            OperatingSystem system = Environment.OSVersion;
            Enable(
                (int)ServicePointManager.SecurityProtocol,
                system.Platform != PlatformID.Win32NT || system.Version >= new Version(6, 2),
                delegate(int protocols) { ServicePointManager.SecurityProtocol = (SecurityProtocolType)protocols; });
        }

        /// <summary>Suma TLS 1.2 a los protocolos que ya estaban: el resto del programa puede necesitarlos.</summary>
        internal static void Enable(int current, bool systemEnablesTls12, Action<int> apply)
        {
            if ((current & Tls12) != 0) return;
            // 0 es "lo que diga Windows", y desde Windows 8 incluye TLS 1.2. En Windows 7 no, y hay que nombrar los que quedan
            if (current == 0 && systemEnablesTls12) return;
            try
            {
                apply((current == 0 ? Tls10 | Tls11 : current) | Tls12);
            }
            catch (NotSupportedException cause)
            {
                throw new FacturearException(
                    Environment.Version.Major < 4
                        ? "Este equipo no puede usar TLS 1.2, que facture.ar necesita: a .NET Framework 3.5 le faltan actualizaciones. Instalá las de Windows."
                        : "Este equipo no puede usar TLS 1.2, que facture.ar necesita. Instalá .NET Framework 4.5 o más nuevo: el programa no hay que cambiarlo.",
                    cause);
            }
        }
    }

    // --------------------------------------------------------------- Recursos

    /// <summary>Facturas, notas de crédito y notas de débito.</summary>
    public sealed class Invoices
    {
        private const string Root = "/api/invoices";
        private readonly FacturearClient _client;

        internal Invoices(FacturearClient client)
        {
            _client = client;
        }

        /// <summary>Encola una factura. Responde enseguida, antes que ARCA: el resultado llega al lote o por webhook.</summary>
        /// <param name="invoice">La factura.</param>
        /// <param name="idempotencyKey">Una clave por factura. Si no la mandás, el SDK genera un UUID.</param>
        public Queued Create(CreateInvoice invoice, string idempotencyKey = null)
        {
            if (invoice == null) throw new ArgumentNullException("invoice");
            return _client.Queue<Queued>("POST", Root, invoice, idempotencyKey);
        }

        /// <summary>Encola de 1 a 500 facturas en un lote. La clave vale para el lote entero.</summary>
        public Queued CreateBatch(IEnumerable<CreateInvoice> invoices, string idempotencyKey = null)
        {
            return _client.Queue<Queued>("POST", Root, new List<CreateInvoice>(invoices), idempotencyKey);
        }

        /// <summary>Emite una factura y espera a ARCA. Devuelve la factura autorizada.</summary>
        /// <param name="invoice">La factura.</param>
        /// <param name="idempotencyKey">Una clave por factura. Si no la mandás, el SDK genera un UUID.</param>
        /// <param name="wait">Cuánto esperar a que termine el lote. Por defecto, 60 segundos.</param>
        /// <param name="poll">Cada cuánto consultar. Por defecto, 1 segundo.</param>
        /// <exception cref="InvoiceRejectedException">ARCA la rechazó.</exception>
        /// <exception cref="BatchTimeoutException">Tarda más de <paramref name="wait"/>: la factura todavía puede salir autorizada.</exception>
        public Invoice CreateAndWait(CreateInvoice invoice, string idempotencyKey = null, TimeSpan? wait = null, TimeSpan? poll = null)
        {
            return _client.Batches.FirstInvoice(Create(invoice, idempotencyKey), wait, poll);
        }

        public InvoicePage List(ListInvoicesParams filters = null)
        {
            if (filters == null) filters = new ListInvoicesParams();
            var query = new Dictionary<string, object>
            {
                { "page", filters.Page },
                { "limit", filters.Limit },
                { "status", filters.Status },
                { "cuit", filters.Cuit },
                { "cuitId", filters.CuitId },
                { "comprobante", filters.Comprobante },
                { "tipo", filters.Tipo },
                { "receptor", filters.Receptor },
                { "search", filters.Search },
            };
            return _client.Call<InvoicePage>("GET", Root, query, null);
        }

        public Invoice Get(string id)
        {
            return _client.Call<Invoice>("GET", Path(id), null, null);
        }

        /// <summary>El PDF del comprobante.</summary>
        public byte[] Pdf(string id)
        {
            var query = new Dictionary<string, object> { { "download", "true" } };
            return _client.Request("GET", Path(id) + "/pdf", query, accept: "application/pdf").Data;
        }

        /// <summary>La respuesta de ARCA en XML.</summary>
        public string Xml(string id)
        {
            return Encoding.UTF8.GetString(_client.Request("GET", Path(id) + "/xml", accept: "application/xml").Data);
        }

        /// <summary>Manda el PDF por mail, a entre 1 y 5 direcciones.</summary>
        public EmailResult Email(string id, IEnumerable<string> recipients, string message = null)
        {
            var body = new Dictionary<string, object> { { "to", new List<string>(recipients) } };
            if (message != null) body["message"] = message;
            return _client.Call<EmailResult>("POST", Path(id) + "/email", null, body);
        }

        /// <summary>Anula la factura entera con una nota de crédito. En producción no se puede deshacer.</summary>
        public QueuedCreditNote Void(string id, string idempotencyKey = null)
        {
            return _client.Queue<QueuedCreditNote>("POST", Path(id) + "/credit-note", null, idempotencyKey);
        }

        /// <summary>Anula la factura y espera la nota de crédito autorizada.</summary>
        public Invoice VoidAndWait(string id, string idempotencyKey = null, TimeSpan? wait = null, TimeSpan? poll = null)
        {
            return _client.Batches.FirstInvoice(Void(id, idempotencyKey), wait, poll);
        }

        private static string Path(string id)
        {
            return Root + "/" + FacturearClient.Segment(id);
        }
    }

    /// <summary>Lotes: toda factura que se emite por API pasa por uno.</summary>
    public sealed class Batches
    {
        private const string Root = "/api/invoices/batches";
        private readonly FacturearClient _client;

        internal Batches(FacturearClient client)
        {
            _client = client;
        }

        public Batch Get(string id)
        {
            return _client.Call<Batch>("GET", Path(id), null, null);
        }

        public BatchPage List(int? page = null, int? limit = null)
        {
            return _client.Call<BatchPage>("GET", Root, new Dictionary<string, object> { { "page", page }, { "limit", limit } }, null);
        }

        /// <summary>Agrega facturas a un lote que todavía no terminó.</summary>
        public Queued Add(string id, IEnumerable<CreateInvoice> invoices, string idempotencyKey = null)
        {
            return _client.Queue<Queued>("PATCH", Path(id), new List<CreateInvoice>(invoices), idempotencyKey);
        }

        /// <summary>Vuelve a encolar un ítem en error, con los mismos datos. Hasta 5 veces por ítem.</summary>
        public RetryResult RetryItem(string batchId, string itemId)
        {
            return _client.Call<RetryResult>("POST", Path(batchId) + "/items/" + FacturearClient.Segment(itemId) + "/retry", null, null);
        }

        /// <summary>Espera a que el lote termine, con o sin errores.</summary>
        /// <param name="id">El lote.</param>
        /// <param name="wait">Cuánto esperar. Por defecto, 60 segundos.</param>
        /// <param name="poll">Cada cuánto consultar. Por defecto, 1 segundo.</param>
        /// <exception cref="BatchTimeoutException">No terminó en ese tiempo.</exception>
        public Batch Wait(string id, TimeSpan? wait = null, TimeSpan? poll = null)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (true)
            {
                Batch batch = Get(id);
                if (batch.Status != "pending" && batch.Status != "processing") return batch;
                TimeSpan left = (wait ?? TimeSpan.FromSeconds(60)) - elapsed.Elapsed;
                if (left <= TimeSpan.Zero) throw new BatchTimeoutException(id);
                TimeSpan pause = poll ?? TimeSpan.FromSeconds(1);
                Thread.Sleep(pause < left ? pause : left);
            }
        }

        internal Invoice FirstInvoice(Queued queued, TimeSpan? wait, TimeSpan? poll)
        {
            try
            {
                Batch batch = Wait(queued.BatchId, wait, poll);
                if (batch.Items.Count == 0) throw new FacturearException("El lote " + batch.Id + " no tiene facturas");
                BatchItem item = batch.Items[0];
                string invoiceId = item.ResponseBody["invoiceId"].ToString();
                if (item.Status != "completed" || invoiceId.Length == 0)
                {
                    throw new InvoiceRejectedException(FacturearClient.ErrorMessagesOf(item), batch.Id, item);
                }
                return _client.Invoices.Get(invoiceId);
            }
            catch (FacturearException e)
            {
                // La factura ya está encolada: quien reintente necesita la clave con la que se mandó
                e.IdempotencyKey = queued.IdempotencyKey;
                throw;
            }
        }

        private static string Path(string id)
        {
            return Root + "/" + FacturearClient.Segment(id);
        }
    }

    /// <summary>Avisos a tu servidor. Para comprobar los que llegan, usá <c>FacturearClient.VerifyWebhook</c>.</summary>
    public sealed class Webhooks
    {
        private const string Root = "/api/webhooks";
        private readonly FacturearClient _client;

        internal Webhooks(FacturearClient client)
        {
            _client = client;
        }

        public IList<Webhook> List()
        {
            return _client.CallList<Webhook>("GET", Root);
        }

        /// <summary>Necesita una clave de producción. <see cref="Webhook.Secret"/> viene una sola vez: guardalo.</summary>
        /// <param name="url">Adónde mandar los avisos.</param>
        /// <param name="events">Ver <see cref="WebhookEvent"/>.</param>
        /// <param name="headers">Headers que facture.ar suma a cada aviso.</param>
        public Webhook Create(string url, IEnumerable<string> events, IDictionary<string, string> headers = null)
        {
            var body = new Dictionary<string, object> { { "url", url }, { "events", new List<string>(events) } };
            if (headers != null) body["headers"] = new Dictionary<string, string>(headers);
            return _client.Call<Webhook>("POST", Root, null, body);
        }

        public Webhook Update(string id, WebhookUpdate changes)
        {
            var body = new Dictionary<string, object>();
            if (changes.Url != null) body["url"] = changes.Url;
            if (changes.Events != null) body["events"] = changes.Events;
            if (changes.Headers != null) body["headers"] = new Dictionary<string, string>(changes.Headers);
            if (changes.ClearHeaders) body["headers"] = null;
            if (changes.IsActive != null) body["isActive"] = changes.IsActive;
            return _client.Call<Webhook>("PUT", Path(id), null, body);
        }

        public bool Delete(string id)
        {
            return _client.Call<Deleted>("DELETE", Path(id), null, null).Success;
        }

        private static string Path(string id)
        {
            return Root + "/" + FacturearClient.Segment(id);
        }

        private sealed class Deleted : ApiObject
        {
            public bool Success { get; private set; }

            internal override void Load(ResponseFields fields)
            {
                Success = fields.Bool("success") ?? false;
            }
        }
    }

    internal static class WebhookSignature
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static WebhookPayload Verify(byte[] rawBody, string signature, string secret, TimeSpan tolerance, DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(secret)) throw new WebhookSignatureException("Falta el secreto de firma (whsec_...)");
            long? timestamp = null;
            string signed = "";
            var received = new List<string>();
            foreach (string part in (signature ?? "").Split(','))
            {
                string[] pair = part.Trim().Split(new[] { '=' }, 2);
                if (pair.Length < 2 || pair[1].Length == 0) continue;
                long seconds;
                if (pair[0] == "t" && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                {
                    timestamp = seconds;
                    signed = pair[1];
                }
                if (pair[0] == "v1") received.Add(pair[1]);
            }
            if (timestamp == null || received.Count == 0) throw new WebhookSignatureException("El header Facturear-Signature falta o está mal formado");

            byte[] prefix = Encoding.ASCII.GetBytes(signed + ".");
            var message = new byte[prefix.Length + rawBody.Length];
            prefix.CopyTo(message, 0);
            rawBody.CopyTo(message, prefix.Length);
            string expected;
            using (var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret)))
            {
                expected = BitConverter.ToString(hmac.ComputeHash(message)).Replace("-", "").ToLowerInvariant();
            }
            bool valid = false;
            foreach (string value in received) valid |= FixedTimeEquals(expected, value.ToLowerInvariant());
            if (!valid) throw new WebhookSignatureException("La firma no coincide");

            if (tolerance > TimeSpan.Zero && Math.Abs(Math.Floor((now.UtcDateTime - Epoch).TotalSeconds) - timestamp.Value) > tolerance.TotalSeconds)
            {
                throw new WebhookSignatureException("El aviso es demasiado viejo");
            }
            try
            {
                return ApiObject.Read<WebhookPayload>(JsonValue.Parse(Encoding.UTF8.GetString(rawBody)));
            }
            catch (FormatException cause)
            {
                throw new FacturearException("El aviso no tiene el JSON esperado", cause);
            }
        }

        /// <summary>Compara en tiempo constante.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool FixedTimeEquals(string left, string right)
        {
            if (left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }

    // ------------------------------------------------------------- Constantes

    /// <summary>Códigos de ARCA para <c>InvoiceType</c>.</summary>
    public static class InvoiceType
    {
        public const int FacturaA = 1;
        public const int NotaDebitoA = 2;
        public const int NotaCreditoA = 3;
        public const int FacturaB = 6;
        public const int NotaDebitoB = 7;
        public const int NotaCreditoB = 8;
        public const int FacturaC = 11;
        public const int NotaDebitoC = 12;
        public const int NotaCreditoC = 13;
        public const int FacturaE = 19;
        public const int NotaDebitoE = 20;
        public const int NotaCreditoE = 21;
    }

    /// <summary>Códigos de ARCA para <c>DocTipo</c>.</summary>
    public static class DocType
    {
        public const int Cuit = 80;
        public const int Cuil = 86;
        public const int Dni = 96;
        public const int ConsumidorFinal = 99;
    }

    /// <summary>Códigos de ARCA para <see cref="Iva.Id"/>.</summary>
    public static class IvaRate
    {
        public const int Iva0 = 3;
        public const int Iva10_5 = 4;
        public const int Iva21 = 5;
        public const int Iva27 = 6;
        public const int Iva5 = 8;
        public const int Iva2_5 = 9;
    }

    /// <summary>Eventos que puede avisar un webhook.</summary>
    public static class WebhookEvent
    {
        public const string InvoiceCompleted = "invoice.completed";
        public const string InvoiceFailed = "invoice.failed";
        public const string BatchCompleted = "batch.completed";
        public const string DraftReviewRequired = "draft.review_required";
        public const string DfeMessageReceived = "dfe.message.received";
        public const string TaxAccountUpdated = "tax_account.updated";
    }

    // ---------------------------------------------------------------- Pedidos

    /// <summary>Una factura para emitir. Solo <see cref="ImpTotal"/> es obligatorio: el resto sale de la configuración del CUIT.</summary>
    public sealed class CreateInvoice : IRequestObject
    {
        public CreateInvoice()
        {
            Extra = new Dictionary<string, object>();
        }

        /// <summary>Total, con IVA y tributos incluidos.</summary>
        public decimal ImpTotal { get; set; }

        /// <summary>CUIT emisor. Si no se manda, se usa el CUIT por defecto de la cuenta.</summary>
        public string Cuit { get; set; }

        public string CuitId { get; set; }

        public string Description { get; set; }

        /// <summary>Código de ARCA, ver <see cref="DocType"/>. Por defecto 99, consumidor final.</summary>
        public int? DocTipo { get; set; }

        public long? DocNro { get; set; }

        /// <summary>Condición frente al IVA del receptor: 1 responsable inscripto, 5 consumidor final, 6 monotributo.</summary>
        public int? CondicionIVAReceptorId { get; set; }

        public string ClientName { get; set; }

        public string ClientAddress { get; set; }

        /// <summary>contado, cuenta_corriente, tarjeta_debito, tarjeta_credito, transferencia, cheque u otra.</summary>
        public string CondicionVenta { get; set; }

        /// <summary>Manda el PDF a estos mails cuando ARCA autoriza (hasta 5).</summary>
        public IList<string> EmailTo { get; set; }

        /// <summary>Código de ARCA, ver <see cref="Facturear.InvoiceType"/>.</summary>
        public int? InvoiceType { get; set; }

        public int? PtoVta { get; set; }

        /// <summary>1 productos, 2 servicios, 3 los dos.</summary>
        public int? Concepto { get; set; }

        /// <summary>Fecha del comprobante, AAAAMMDD: <c>fecha.ToString("yyyyMMdd")</c>.</summary>
        public string CbteFch { get; set; }

        public string FchServDesde { get; set; }

        public string FchServHasta { get; set; }

        public string FchVtoPago { get; set; }

        /// <summary>Moneda, código de ARCA: PES, DOL, 060 (euro).</summary>
        public string MonId { get; set; }

        public decimal? MonCotiz { get; set; }

        /// <summary>Datos del cliente del exterior, para la Factura E.</summary>
        public ExportData Export { get; set; }

        public decimal? ImpNeto { get; set; }

        public decimal? ImpIVA { get; set; }

        public decimal? ImpTrib { get; set; }

        public decimal? ImpTotConc { get; set; }

        public decimal? ImpOpEx { get; set; }

        /// <summary>Desglose por alícuota.</summary>
        public IList<Iva> Iva { get; set; }

        public IList<Tributo> Tributos { get; set; }

        public IList<Opcional> Opcionales { get; set; }

        public IList<Comprador> Compradores { get; set; }

        public PeriodoAsoc PeriodoAsoc { get; set; }

        public IList<Actividad> Actividades { get; set; }

        /// <summary>Renglones que se imprimen en el comprobante.</summary>
        public IList<InvoiceLine> Items { get; set; }

        /// <summary>Comprobantes asociados: ARCA los exige en notas de crédito y débito.</summary>
        public IList<CbteAsoc> CbtesAsoc { get; set; }

        /// <summary>Campos que el SDK todavía no conoce, con su nombre en la API.</summary>
        public IDictionary<string, object> Extra { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("impTotal", ImpTotal);
            fields.Add("cuit", Cuit);
            fields.Add("cuitId", CuitId);
            fields.Add("description", Description);
            fields.Add("docTipo", DocTipo);
            fields.Add("docNro", DocNro);
            fields.Add("condicionIVAReceptorId", CondicionIVAReceptorId);
            fields.Add("clientName", ClientName);
            fields.Add("clientAddress", ClientAddress);
            fields.Add("condicionVenta", CondicionVenta);
            fields.Add("emailTo", EmailTo);
            fields.Add("invoiceType", InvoiceType);
            fields.Add("ptoVta", PtoVta);
            fields.Add("concepto", Concepto);
            fields.Add("cbteFch", CbteFch);
            fields.Add("fchServDesde", FchServDesde);
            fields.Add("fchServHasta", FchServHasta);
            fields.Add("fchVtoPago", FchVtoPago);
            fields.Add("monId", MonId);
            fields.Add("monCotiz", MonCotiz);
            fields.Add("export", Export);
            fields.Add("impNeto", ImpNeto);
            fields.Add("impIVA", ImpIVA);
            fields.Add("impTrib", ImpTrib);
            fields.Add("impTotConc", ImpTotConc);
            fields.Add("impOpEx", ImpOpEx);
            fields.Add("iva", Iva);
            fields.Add("tributos", Tributos);
            fields.Add("opcionales", Opcionales);
            fields.Add("compradores", Compradores);
            fields.Add("periodoAsoc", PeriodoAsoc);
            fields.Add("actividades", Actividades);
            fields.Add("items", Items);
            fields.Add("cbtesAsoc", CbtesAsoc);
            if (Extra == null) return;
            foreach (KeyValuePair<string, object> field in Extra) fields.Add(field.Key, field.Value);
        }
    }

    /// <summary>Un renglón del comprobante.</summary>
    public sealed class InvoiceLine : IRequestObject
    {
        public string Description { get; set; }

        public decimal Quantity { get; set; }

        public decimal UnitPrice { get; set; }

        /// <summary>Porcentaje de descuento, de 0 a 100.</summary>
        public decimal Discount { get; set; }

        /// <summary>Porcentaje de IVA. En comprobantes C va 0.</summary>
        public decimal IvaRate { get; set; }

        public decimal Subtotal { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("description", Description ?? "");
            fields.Add("quantity", Quantity);
            fields.Add("unitPrice", UnitPrice);
            fields.Add("discount", Discount);
            fields.Add("ivaRate", IvaRate);
            fields.Add("subtotal", Subtotal);
        }
    }

    /// <summary>Datos del cliente del exterior, para la Factura E.</summary>
    public sealed class ExportData : IRequestObject
    {
        /// <summary>Código de país de ARCA (212 es Estados Unidos).</summary>
        public int Country { get; set; }

        /// <summary>CUIT país de ARCA.</summary>
        public long CountryCuit { get; set; }

        public string ClientAddress { get; set; }

        /// <summary>1 bienes, 2 servicios, 4 otros.</summary>
        public int? Kind { get; set; }

        public string TaxId { get; set; }

        /// <summary>1 español, 2 inglés, 3 portugués.</summary>
        public int? Language { get; set; }

        public string PaymentDate { get; set; }

        public string PaymentTerms { get; set; }

        public string Incoterms { get; set; }

        public string IncotermsDetail { get; set; }

        /// <summary>S o N.</summary>
        public string Permit { get; set; }

        public bool? PaidInSameCurrency { get; set; }

        public string CommercialNotes { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("country", Country);
            fields.Add("countryCuit", CountryCuit);
            fields.Add("clientAddress", ClientAddress ?? "");
            fields.Add("kind", Kind);
            fields.Add("taxId", TaxId);
            fields.Add("language", Language);
            fields.Add("paymentDate", PaymentDate);
            fields.Add("paymentTerms", PaymentTerms);
            fields.Add("incoterms", Incoterms);
            fields.Add("incotermsDetail", IncotermsDetail);
            fields.Add("permit", Permit);
            fields.Add("paidInSameCurrency", PaidInSameCurrency);
            fields.Add("commercialNotes", CommercialNotes);
        }
    }

    /// <summary>IVA de una alícuota. <see cref="Id"/> es el código de ARCA, ver <see cref="IvaRate"/>.</summary>
    public sealed class Iva : IRequestObject
    {
        public int Id { get; set; }

        public decimal BaseImp { get; set; }

        public decimal Importe { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("id", Id);
            fields.Add("baseImp", BaseImp);
            fields.Add("importe", Importe);
        }
    }

    /// <summary>Otro tributo de ARCA, por ejemplo una percepción. <see cref="Alic"/> es el porcentaje.</summary>
    public sealed class Tributo : IRequestObject
    {
        public int Id { get; set; }

        public string Desc { get; set; }

        public decimal BaseImp { get; set; }

        public decimal Alic { get; set; }

        public decimal Importe { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("id", Id);
            fields.Add("desc", Desc ?? "");
            fields.Add("baseImp", BaseImp);
            fields.Add("alic", Alic);
            fields.Add("importe", Importe);
        }
    }

    /// <summary>Un dato opcional de ARCA, por ejemplo el CBU en una Factura de Crédito MiPyME.</summary>
    public sealed class Opcional : IRequestObject
    {
        public string Id { get; set; }

        public string Valor { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("id", Id ?? "");
            fields.Add("valor", Valor ?? "");
        }
    }

    /// <summary>Uno de varios receptores del mismo comprobante.</summary>
    public sealed class Comprador : IRequestObject
    {
        public int DocTipo { get; set; }

        public long DocNro { get; set; }

        public decimal Porcentaje { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("docTipo", DocTipo);
            fields.Add("docNro", DocNro);
            fields.Add("porcentaje", Porcentaje);
        }
    }

    /// <summary>El período al que se refiere una nota de crédito o débito, en AAAAMMDD.</summary>
    public sealed class PeriodoAsoc : IRequestObject
    {
        public string FchDesde { get; set; }

        public string FchHasta { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("fchDesde", FchDesde ?? "");
            fields.Add("fchHasta", FchHasta ?? "");
        }
    }

    /// <summary>Código de actividad del emisor.</summary>
    public sealed class Actividad : IRequestObject
    {
        public long Id { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("id", Id);
        }
    }

    /// <summary>Un comprobante asociado.</summary>
    public sealed class CbteAsoc : IRequestObject
    {
        public int Tipo { get; set; }

        public int PtoVta { get; set; }

        public long Nro { get; set; }

        public string Cuit { get; set; }

        /// <summary>AAAAMMDD.</summary>
        public string CbteFch { get; set; }

        void IRequestObject.Save(RequestFields fields)
        {
            fields.Add("tipo", Tipo);
            fields.Add("ptoVta", PtoVta);
            fields.Add("nro", Nro);
            fields.Add("cuit", Cuit);
            fields.Add("cbteFch", CbteFch);
        }
    }

    /// <summary>Filtros para buscar facturas. Todos son opcionales.</summary>
    public sealed class ListInvoicesParams
    {
        public int? Page { get; set; }

        /// <summary>De 1 a 100.</summary>
        public int? Limit { get; set; }

        /// <summary>success, error o processing.</summary>
        public string Status { get; set; }

        public string Cuit { get; set; }

        public string CuitId { get; set; }

        /// <summary>Número de comprobante, sin el punto de venta.</summary>
        public long? Comprobante { get; set; }

        /// <summary>Código de ARCA, ver <see cref="InvoiceType"/>.</summary>
        public int? Tipo { get; set; }

        public string Receptor { get; set; }

        public string Search { get; set; }
    }

    /// <summary>Cambios a un webhook. Lo que no se carga queda como estaba.</summary>
    public sealed class WebhookUpdate
    {
        public string Url { get; set; }

        /// <summary>Ver <see cref="WebhookEvent"/>.</summary>
        public IList<string> Events { get; set; }

        public IDictionary<string, string> Headers { get; set; }

        /// <summary>Borra los headers que tenía.</summary>
        public bool ClearHeaders { get; set; }

        public bool? IsActive { get; set; }
    }

    // ------------------------------------------------------------- Respuestas

    /// <summary>Una respuesta de la API. Los campos que el SDK no conoce quedan en <see cref="Extra"/>.</summary>
    public abstract class ApiObject
    {
        internal ApiObject()
        {
            Extra = JsonValue.Null;
        }

        public JsonValue Extra { get; set; }

        internal abstract void Load(ResponseFields fields);

        /// <exception cref="FormatException">Si no tiene la forma esperada.</exception>
        internal static T Read<T>(JsonValue json)
            where T : ApiObject, new()
        {
            var fields = new ResponseFields(json);
            var result = new T();
            result.Load(fields);
            result.Extra = fields.Rest();
            return result;
        }

        internal static IList<T> ReadList<T>(JsonValue json)
            where T : ApiObject, new()
        {
            if (!json.IsArray) throw new FormatException("Se esperaba una lista");
            var list = new List<T>();
            foreach (JsonValue item in json) list.Add(Read<T>(item));
            return list;
        }
    }

    /// <summary>Un pedido aceptado y encolado.</summary>
    public class Queued : ApiObject
    {
        public string Status { get; set; }

        public string BatchId { get; set; }

        public bool Batch { get; set; }

        public int? Count { get; set; }

        public string Message { get; set; }

        /// <summary>La clave con la que se mandó. Guardala: reenviar con la misma no duplica la factura.</summary>
        public string IdempotencyKey { get; set; }

        /// <summary>true si es la respuesta guardada de un pedido anterior con la misma clave.</summary>
        public bool Replayed { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Status = fields.Text("status");
            BatchId = fields.Required("batchId");
            Batch = fields.Bool("batch") ?? false;
            Count = fields.Int("count");
            Message = fields.Text("message");
        }
    }

    /// <summary>Una anulación encolada.</summary>
    public sealed class QueuedCreditNote : Queued
    {
        /// <summary>La factura que se anula, por ejemplo "Factura C 0003-00000012".</summary>
        public string Voids { get; set; }

        internal override void Load(ResponseFields fields)
        {
            base.Load(fields);
            Voids = fields.Text("voids");
        }
    }

    /// <summary>Un comprobante emitido.</summary>
    public sealed class Invoice : ApiObject
    {
        public Invoice()
        {
            FeCAEReq = FeCabResp = Cuit = JsonValue.Null;
        }

        public string Id { get; set; }

        /// <summary>production o homologation.</summary>
        public string Environment { get; set; }

        /// <summary>success, error o processing.</summary>
        public string Status { get; set; }

        public decimal? Amount { get; set; }

        public int? VoucherNumber { get; set; }

        public int? PtoVta { get; set; }

        /// <summary>Código de ARCA, ver <see cref="Facturear.InvoiceType"/>.</summary>
        public int? InvoiceType { get; set; }

        public string Description { get; set; }

        public string ErrorMessage { get; set; }

        /// <summary>Lo que se mandó a ARCA.</summary>
        public JsonValue FeCAEReq { get; set; }

        /// <summary>Lo que respondió ARCA. Para el CAE, usá <see cref="FacturearClient.CaeOf"/>.</summary>
        public JsonValue FeCabResp { get; set; }

        /// <summary>El CUIT emisor; el número está en <c>number</c>.</summary>
        public JsonValue Cuit { get; set; }

        /// <summary>Id de la nota de crédito que la anuló, si hay una (solo en <see cref="Invoices.List"/>).</summary>
        public string VoidedBy { get; set; }

        public DateTimeOffset? CreatedAt { get; set; }

        public DateTimeOffset? UpdatedAt { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Id = fields.Required("id");
            Environment = fields.Text("environment");
            Status = fields.Required("status");
            Amount = fields.Decimal("amount");
            VoucherNumber = fields.Int("voucherNumber");
            PtoVta = fields.Int("ptoVta");
            InvoiceType = fields.Int("invoiceType");
            Description = fields.Text("description");
            ErrorMessage = fields.Text("errorMessage");
            FeCAEReq = fields.Json("feCAEReq");
            FeCabResp = fields.Json("feCabResp");
            Cuit = fields.Json("cuit");
            VoidedBy = fields.Text("voidedBy");
            CreatedAt = fields.Date("createdAt");
            UpdatedAt = fields.Date("updatedAt");
        }
    }

    /// <summary>Una página de facturas.</summary>
    public sealed class InvoicePage : ApiObject
    {
        public InvoicePage()
        {
            Invoices = new List<Invoice>();
            Pagination = new Pagination();
        }

        public IList<Invoice> Invoices { get; set; }

        public Pagination Pagination { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Invoices = ReadList<Invoice>(fields.Json("invoices"));
            Pagination = Pagination.From(fields.Json("pagination"));
        }
    }

    /// <summary>Una página de lotes en resumen. Para ver las facturas de uno, usá <see cref="Batches.Get"/>.</summary>
    public sealed class BatchPage : ApiObject
    {
        public BatchPage()
        {
            Batches = new List<JsonValue>();
            Pagination = new Pagination();
        }

        public IList<JsonValue> Batches { get; set; }

        public Pagination Pagination { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Batches = new List<JsonValue>(fields.Json("batches"));
            Pagination = Pagination.From(fields.Json("pagination"));
        }
    }

    public sealed class Pagination : ApiObject
    {
        public int Page { get; set; }

        public int Limit { get; set; }

        public int TotalCount { get; set; }

        public int TotalPages { get; set; }

        public bool HasNextPage { get; set; }

        public bool HasPrevPage { get; set; }

        internal static Pagination From(JsonValue json)
        {
            return json.IsObject ? Read<Pagination>(json) : new Pagination();
        }

        internal override void Load(ResponseFields fields)
        {
            Page = fields.Int("page") ?? 0;
            Limit = fields.Int("limit") ?? 0;
            TotalCount = fields.Int("totalCount") ?? 0;
            TotalPages = fields.Int("totalPages") ?? 0;
            HasNextPage = fields.Bool("hasNextPage") ?? false;
            HasPrevPage = fields.Bool("hasPrevPage") ?? false;
        }
    }

    /// <summary>Un lote de facturas.</summary>
    public sealed class Batch : ApiObject
    {
        public Batch()
        {
            Items = new List<BatchItem>();
        }

        public string Id { get; set; }

        /// <summary>pending, processing, completed, completed_with_errors o error.</summary>
        public string Status { get; set; }

        public int TotalItems { get; set; }

        public int ProcessedItems { get; set; }

        public int SuccessfulItems { get; set; }

        public int FailedItems { get; set; }

        public string Environment { get; set; }

        public IList<BatchItem> Items { get; set; }

        public DateTimeOffset? CreatedAt { get; set; }

        public DateTimeOffset? UpdatedAt { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Id = fields.Required("id");
            Status = fields.Required("status");
            TotalItems = fields.Int("totalItems") ?? 0;
            ProcessedItems = fields.Int("processedItems") ?? 0;
            SuccessfulItems = fields.Int("successfulItems") ?? 0;
            FailedItems = fields.Int("failedItems") ?? 0;
            Environment = fields.Text("environment");
            JsonValue items = fields.Json("items");
            if (!items.IsNull) Items = ReadList<BatchItem>(items);
            CreatedAt = fields.Date("createdAt");
            UpdatedAt = fields.Date("updatedAt");
        }
    }

    /// <summary>Una factura dentro de un lote.</summary>
    public sealed class BatchItem : ApiObject
    {
        public BatchItem()
        {
            RequestBody = ResponseBody = Cuit = JsonValue.Null;
        }

        public string Id { get; set; }

        /// <summary>pending, processing, completed o error.</summary>
        public string Status { get; set; }

        /// <summary>Posición en el pedido.</summary>
        public int Order { get; set; }

        /// <summary>La factura como se encoló.</summary>
        public JsonValue RequestBody { get; set; }

        /// <summary>El resultado, vacío si todavía no hay. Para los rechazos, usá <see cref="FacturearClient.ErrorMessagesOf"/>.</summary>
        public JsonValue ResponseBody { get; set; }

        public JsonValue Cuit { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Id = fields.Text("id");
            Status = fields.Text("status");
            Order = fields.Int("order") ?? 0;
            RequestBody = fields.Json("requestBody");
            ResponseBody = fields.Json("responseBody");
            Cuit = fields.Json("cuit");
        }
    }

    public sealed class EmailResult : ApiObject
    {
        public EmailResult()
        {
            To = new List<string>();
        }

        public bool Sent { get; set; }

        public IList<string> To { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Sent = fields.Bool("sent") ?? false;
            To = fields.Texts("to");
        }
    }

    public sealed class RetryResult : ApiObject
    {
        public bool Success { get; set; }

        public string ItemId { get; set; }

        public string NewStatus { get; set; }

        public int? ManualRetryCount { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Success = fields.Bool("success") ?? false;
            ItemId = fields.Text("itemId");
            NewStatus = fields.Text("newStatus");
            ManualRetryCount = fields.Int("manualRetryCount");
        }
    }

    public sealed class Webhook : ApiObject
    {
        public Webhook()
        {
            Events = new List<string>();
        }

        public string Id { get; set; }

        public string Url { get; set; }

        /// <summary>Ver <see cref="WebhookEvent"/>.</summary>
        public IList<string> Events { get; set; }

        /// <summary>null si no tiene.</summary>
        public IDictionary<string, string> Headers { get; set; }

        public bool IsActive { get; set; }

        /// <summary>El secreto de firma. Viene solo al crear el webhook.</summary>
        public string Secret { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Id = fields.Required("id");
            Url = fields.Text("url");
            Events = fields.Texts("events");
            JsonValue headers = fields.Json("headers");
            if (headers.IsObject)
            {
                Headers = new Dictionary<string, string>();
                foreach (string name in headers.Names) Headers[name] = headers[name].ToString();
            }
            IsActive = fields.Bool("isActive") ?? false;
            Secret = fields.Text("secret");
        }
    }

    /// <summary>Lo que llega a tu servidor. Los campos propios de cada evento están en <see cref="ApiObject.Extra"/>.</summary>
    public sealed class WebhookPayload : ApiObject
    {
        /// <summary>El mismo en cada reintento: usalo para no procesar dos veces el mismo evento.</summary>
        public string Id { get; set; }

        /// <summary>Ver <see cref="WebhookEvent"/>.</summary>
        public string Event { get; set; }

        public string Environment { get; set; }

        public DateTimeOffset? Timestamp { get; set; }

        internal override void Load(ResponseFields fields)
        {
            Id = fields.Text("id");
            Event = fields.Text("event");
            Environment = fields.Text("environment");
            Timestamp = fields.Date("timestamp");
        }
    }

    /// <summary>Código de Autorización Electrónico de ARCA.</summary>
    public sealed class Cae
    {
        public Cae(string code, string expiresAt)
        {
            Code = code;
            ExpiresAt = expiresAt;
        }

        public string Code { get; private set; }

        /// <summary>Vencimiento, AAAAMMDD.</summary>
        public string ExpiresAt { get; private set; }

        public override string ToString()
        {
            return Code;
        }
    }

    // ---------------------------------------------------------------- Errores

    /// <summary>Base de todos los errores del SDK.</summary>
    public class FacturearException : Exception
    {
        public FacturearException(string message, Exception innerException = null)
            : base(message, innerException)
        {
        }

        /// <summary>La clave del pedido, si llevaba una. Reintentá con la misma: con otra saldría una segunda factura.</summary>
        public string IdempotencyKey { get; internal set; }
    }

    /// <summary>La API respondió con un error. <see cref="Code"/> es estable: usalo para decidir qué hacer.</summary>
    public class ApiException : FacturearException
    {
        public ApiException(int status, string code, string message, JsonValue body, string idempotencyKey = null, Exception innerException = null)
            : base(message, innerException)
        {
            Status = status;
            Code = code;
            Body = body ?? JsonValue.Null;
            IdempotencyKey = idempotencyKey;
        }

        public int Status { get; private set; }

        public string Code { get; private set; }

        /// <summary>Qué conviene hacer, en palabras de la API.</summary>
        public string Resolution
        {
            get { return Body["resolution"].Text; }
        }

        /// <summary>Errores de validación, si los hay.</summary>
        public JsonValue Details
        {
            get { return Body["details"]; }
        }

        /// <summary>El cuerpo entero de la respuesta. Queda vacío si no era JSON.</summary>
        public JsonValue Body { get; private set; }
    }

    /// <summary>No hubo respuesta: se cortó la conexión o se acabó el tiempo.</summary>
    public class ConnectionException : FacturearException
    {
        public ConnectionException(string message, string idempotencyKey = null, Exception innerException = null)
            : base(message, innerException)
        {
            IdempotencyKey = idempotencyKey;
        }
    }

    /// <summary>ARCA rechazó la factura, o no pasó la validación. Corregila y mandala con una clave nueva.</summary>
    public class InvoiceRejectedException : FacturearException
    {
        public InvoiceRejectedException(IList<string> messages, string batchId, BatchItem item)
            : base(messages.Count == 0 ? "La factura fue rechazada" : string.Join("; ", new List<string>(messages).ToArray()))
        {
            Messages = messages;
            BatchId = batchId;
            Item = item;
        }

        public IList<string> Messages { get; private set; }

        public string BatchId { get; private set; }

        public BatchItem Item { get; private set; }
    }

    /// <summary>
    /// El lote no terminó en el tiempo pedido. La factura todavía puede salir autorizada: seguí el lote con
    /// <see cref="Batches.Wait"/> y no la emitas de nuevo con otra clave.
    /// </summary>
    public class BatchTimeoutException : FacturearException
    {
        public BatchTimeoutException(string batchId)
            : base("El lote " + batchId + " no terminó a tiempo. Seguilo con Batches.Wait() y no emitas la factura de nuevo: todavía puede salir autorizada.")
        {
            BatchId = batchId;
        }

        public string BatchId { get; private set; }
    }

    /// <summary>El aviso no está firmado por facture.ar, o es viejo. No lo proceses.</summary>
    public class WebhookSignatureException : FacturearException
    {
        public WebhookSignatureException(string message)
            : base(message)
        {
        }
    }

    // ------------------------------------------------------------------- JSON

    /// <summary>
    /// Un valor JSON de una respuesta. Buscar algo que no está devuelve un valor vacío, nunca null: se puede encadenar,
    /// <c>factura.FeCabResp["FeDetResp"]["FECAEDetResponse"][0]["CAE"]</c>.
    /// </summary>
    public sealed class JsonValue : IEnumerable<JsonValue>
    {
        internal static readonly JsonValue Null = new JsonValue(null, false);

        // null, bool, string, List<JsonValue> o Dictionary<string, JsonValue>. Un número guarda su texto: así no pierde decimales
        private readonly object _value;
        private readonly bool _isNumber;

        internal JsonValue(object value, bool isNumber)
        {
            _value = value;
            _isNumber = isNumber;
        }

        /// <summary>true si es null o si el campo no vino.</summary>
        public bool IsNull
        {
            get { return _value == null; }
        }

        public bool IsArray
        {
            get { return _value is List<JsonValue>; }
        }

        public bool IsObject
        {
            get { return _value is Dictionary<string, JsonValue>; }
        }

        /// <summary>Cuántos elementos o campos tiene. 0 si no es una lista ni un objeto.</summary>
        public int Count
        {
            get { return IsArray ? Items.Count : IsObject ? Fields.Count : 0; }
        }

        /// <summary>Los nombres de los campos, si es un objeto.</summary>
        public ICollection<string> Names
        {
            get { return IsObject ? (ICollection<string>)new List<string>(Fields.Keys) : new List<string>(); }
        }

        internal string Text
        {
            get { return IsNull ? null : ToString(); }
        }

        internal Dictionary<string, JsonValue> Fields
        {
            get { return (Dictionary<string, JsonValue>)_value; }
        }

        private List<JsonValue> Items
        {
            get { return (List<JsonValue>)_value; }
        }

        /// <summary>Un campo de un objeto.</summary>
        public JsonValue this[string name]
        {
            get
            {
                JsonValue found;
                return IsObject && Fields.TryGetValue(name, out found) ? found : Null;
            }
        }

        /// <summary>Un elemento de una lista, desde 0.</summary>
        public JsonValue this[int index]
        {
            get { return IsArray && index >= 0 && index < Items.Count ? Items[index] : Null; }
        }

        /// <exception cref="FormatException">Si no es JSON.</exception>
        public static JsonValue Parse(string json)
        {
            return new JsonParser(json).Document();
        }

        /// <summary>true si el objeto tiene ese campo, aunque sea null.</summary>
        public bool Contains(string name)
        {
            return IsObject && Fields.ContainsKey(name);
        }

        /// <exception cref="FormatException">Si no es un número.</exception>
        public decimal ToDecimal()
        {
            return decimal.Parse(ToString(), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        /// <exception cref="FormatException">Si no es un número entero.</exception>
        public long ToInt64()
        {
            decimal number = ToDecimal();
            if (number != decimal.Truncate(number)) throw new FormatException("No es un número entero: " + this);
            return decimal.ToInt64(number);
        }

        /// <exception cref="FormatException">Si no es true ni false.</exception>
        public bool ToBoolean()
        {
            if (!(_value is bool)) throw new FormatException("No es true ni false: " + this);
            return (bool)_value;
        }

        /// <summary>Un texto o número tal como vino; "" si es null; el JSON si es una lista o un objeto.</summary>
        public override string ToString()
        {
            return IsNull ? "" : _value as string ?? ToJson();
        }

        public string ToJson()
        {
            return JsonText.Write(this);
        }

        /// <summary>Recorre los elementos de una lista.</summary>
        public IEnumerator<JsonValue> GetEnumerator()
        {
            return (IsArray ? Items : new List<JsonValue>()).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>Lo que hay adentro, para escribirlo. De un número, su texto sin comillas.</summary>
        internal object Raw(out bool isNumber)
        {
            isNumber = _isNumber;
            return _value;
        }
    }

    /// <summary>Un objeto que se manda a la API.</summary>
    internal interface IRequestObject
    {
        void Save(RequestFields fields);
    }

    internal sealed class RequestFields
    {
        internal readonly List<KeyValuePair<string, object>> List = new List<KeyValuePair<string, object>>();

        /// <summary>Lo que es null no se manda.</summary>
        public void Add(string name, object value)
        {
            if (value != null) List.Add(new KeyValuePair<string, object>(name, value));
        }
    }

    /// <summary>
    /// Los campos de una respuesta. Cada uno se saca una vez y el resto va a <see cref="ApiObject.Extra"/>, incluso uno conocido
    /// que vino con otro tipo: la API puede cambiar y un programa viejo tiene que seguir andando.
    /// </summary>
    internal sealed class ResponseFields
    {
        private readonly Dictionary<string, JsonValue> _fields;

        public ResponseFields(JsonValue json)
        {
            if (!json.IsObject) throw new FormatException("Se esperaba un objeto");
            _fields = new Dictionary<string, JsonValue>(json.Fields);
        }

        public JsonValue Rest()
        {
            return new JsonValue(_fields, false);
        }

        /// <summary>Un texto sin el que la respuesta no sirve.</summary>
        public string Required(string name)
        {
            string text = Text(name);
            if (string.IsNullOrEmpty(text)) throw new FormatException("Falta " + name);
            return text;
        }

        public JsonValue Json(string name)
        {
            JsonValue value;
            if (!_fields.TryGetValue(name, out value)) return JsonValue.Null;
            _fields.Remove(name);
            return value;
        }

        public string Text(string name)
        {
            return Take(name, delegate(JsonValue value) { return value.IsArray || value.IsObject ? null : value.Text; });
        }

        public IList<string> Texts(string name)
        {
            var texts = new List<string>();
            foreach (JsonValue value in Json(name)) texts.Add(value.ToString());
            return texts;
        }

        public bool? Bool(string name)
        {
            return Take(name, delegate(JsonValue value) { return value.ToString() == "true" ? true : value.ToString() == "false" ? false : (bool?)null; });
        }

        public decimal? Decimal(string name)
        {
            return Take(name, delegate(JsonValue value)
            {
                decimal number;
                return decimal.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) ? number : (decimal?)null;
            });
        }

        public int? Int(string name)
        {
            return Take(name, delegate(JsonValue value)
            {
                int number;
                return int.TryParse(value.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number) ? number : (int?)null;
            });
        }

        public DateTimeOffset? Date(string name)
        {
            return Take(name, delegate(JsonValue value)
            {
                DateTimeOffset date;
                return DateTimeOffset.TryParse(value.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date) ? date : (DateTimeOffset?)null;
            });
        }

        private T Take<T>(string name, Func<JsonValue, T> convert)
        {
            JsonValue value;
            if (!_fields.TryGetValue(name, out value)) return default(T);
            T result = convert(value);
            if (result != null || value.IsNull) _fields.Remove(name);
            return result;
        }
    }

    /// <summary>Escribe JSON. Los números nunca usan la configuración regional: en Argentina llevarían coma.</summary>
    internal static class JsonText
    {
        public static string Write(object value)
        {
            var json = new StringBuilder();
            Append(json, value);
            return json.ToString();
        }

        private static void Append(StringBuilder json, object value)
        {
            var parsed = value as JsonValue;
            if (parsed != null)
            {
                bool isNumber;
                value = parsed.Raw(out isNumber);
                if (isNumber)
                {
                    json.Append((string)value);
                    return;
                }
            }
            var request = value as IRequestObject;
            if (request != null)
            {
                var fields = new RequestFields();
                request.Save(fields);
                value = fields.List;
            }

            if (value == null) json.Append("null");
            else if (value is string || value is char || value is Guid) AppendText(json, value.ToString());
            else if (value is bool) json.Append((bool)value ? "true" : "false");
            else if (value is decimal) AppendNumber(json, (decimal)value);
            else if (value is double || value is float) AppendDouble(json, Convert.ToDouble(value, CultureInfo.InvariantCulture));
            else if (value is int || value is long || value is short || value is byte || value is uint || value is ulong || value is ushort || value is sbyte)
            {
                json.Append(((IFormattable)value).ToString(null, CultureInfo.InvariantCulture));
            }
            else if (value is IEnumerable<KeyValuePair<string, object>>) AppendObject(json, (IEnumerable<KeyValuePair<string, object>>)value);
            else if (value is IDictionary)
            {
                var fields = new RequestFields();
                foreach (DictionaryEntry field in (IDictionary)value) fields.List.Add(new KeyValuePair<string, object>(field.Key.ToString(), field.Value));
                AppendObject(json, fields.List);
            }
            else if (value is IEnumerable) AppendList(json, (IEnumerable)value);
            else throw new FacturearException("El SDK no sabe pasar a JSON un " + value.GetType().FullName);
        }

        private static void AppendObject(StringBuilder json, IEnumerable<KeyValuePair<string, object>> fields)
        {
            string separator = "{";
            foreach (KeyValuePair<string, object> field in fields)
            {
                json.Append(separator);
                AppendText(json, field.Key);
                json.Append(':');
                Append(json, field.Value);
                separator = ",";
            }
            json.Append(separator == "{" ? "{}" : "}");
        }

        private static void AppendList(StringBuilder json, IEnumerable items)
        {
            string separator = "[";
            foreach (object item in items)
            {
                json.Append(separator);
                Append(json, item);
                separator = ",";
            }
            json.Append(separator == "[" ? "[]" : "]");
        }

        /// <summary>Sin ceros de más: 1210.50 y 1210.5 son el mismo pedido y una misma clave tiene que valer para los dos.</summary>
        private static void AppendNumber(StringBuilder json, decimal value)
        {
            json.Append(value.ToString("0.############################", CultureInfo.InvariantCulture));
        }

        private static void AppendDouble(StringBuilder json, double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) throw new FacturearException("JSON no admite " + value.ToString(CultureInfo.InvariantCulture));
            // Pasar por decimal redondea a 15 cifras: 0.1 + 0.2 sale 0.3
            if (Math.Abs(value) < 1e15) AppendNumber(json, (decimal)value);
            else json.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void AppendText(StringBuilder json, string text)
        {
            json.Append('"');
            foreach (char c in text)
            {
                if (c == '"' || c == '\\') json.Append('\\').Append(c);
                else if (c < ' ') json.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else json.Append(c);
            }
            json.Append('"');
        }
    }

    internal sealed class JsonParser
    {
        private const int MaxDepth = 200;
        private readonly string _json;
        private int _at;

        public JsonParser(string json)
        {
            if (json == null) throw new ArgumentNullException("json");
            _json = json;
            if (json.Length > 0 && json[0] == '\uFEFF') _at = 1;
        }

        public JsonValue Document()
        {
            JsonValue value = Value(0);
            if (Next() != '\0' || _at < _json.Length) throw Unexpected();
            return value;
        }

        private JsonValue Value(int depth)
        {
            if (depth > MaxDepth) throw new FormatException("El JSON tiene demasiados niveles");
            switch (Next())
            {
                case '{': return new JsonValue(Object(depth), false);
                case '[': return new JsonValue(Array(depth), false);
                case '"': return new JsonValue(Text(), false);
                case 't': Word("true"); return new JsonValue(true, false);
                case 'f': Word("false"); return new JsonValue(false, false);
                case 'n': Word("null"); return JsonValue.Null;
                default: return new JsonValue(Number(), true);
            }
        }

        private Dictionary<string, JsonValue> Object(int depth)
        {
            var fields = new Dictionary<string, JsonValue>();
            _at++;
            if (Skip('}')) return fields;
            do
            {
                if (Next() != '"') throw Unexpected();
                string name = Text();
                if (!Skip(':')) throw Unexpected();
                fields[name] = Value(depth + 1);
            }
            while (Skip(','));
            if (!Skip('}')) throw Unexpected();
            return fields;
        }

        private List<JsonValue> Array(int depth)
        {
            var items = new List<JsonValue>();
            _at++;
            if (Skip(']')) return items;
            do items.Add(Value(depth + 1));
            while (Skip(','));
            if (!Skip(']')) throw Unexpected();
            return items;
        }

        private string Text()
        {
            var text = new StringBuilder();
            while (true)
            {
                _at++;
                char c = Current();
                if (c == '"') break;
                if (c < ' ') throw Unexpected();
                if (c != '\\')
                {
                    text.Append(c);
                    continue;
                }
                _at++;
                switch (Current())
                {
                    case '"': text.Append('"'); break;
                    case '\\': text.Append('\\'); break;
                    case '/': text.Append('/'); break;
                    case 'b': text.Append('\b'); break;
                    case 'f': text.Append('\f'); break;
                    case 'n': text.Append('\n'); break;
                    case 'r': text.Append('\r'); break;
                    case 't': text.Append('\t'); break;
                    case 'u':
                        int code;
                        if (_at + 4 >= _json.Length || !int.TryParse(_json.Substring(_at + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code)) throw Unexpected();
                        text.Append((char)code);
                        _at += 4;
                        break;
                    default: throw Unexpected();
                }
            }
            _at++;
            return text.ToString();
        }

        private string Number()
        {
            int start = _at;
            if (Current() == '-') _at++;
            if (Current() == '0') _at++;
            else Digits();
            if (Current() == '.')
            {
                _at++;
                Digits();
            }
            if (Current() == 'e' || Current() == 'E')
            {
                _at++;
                if (Current() == '+' || Current() == '-') _at++;
                Digits();
            }
            return _json.Substring(start, _at - start);
        }

        private void Digits()
        {
            int start = _at;
            while (Current() >= '0' && Current() <= '9') _at++;
            if (_at == start) throw Unexpected();
        }

        private void Word(string word)
        {
            if (string.CompareOrdinal(_json, _at, word, 0, word.Length) != 0) throw Unexpected();
            _at += word.Length;
        }

        private bool Skip(char expected)
        {
            if (Next() != expected) return false;
            _at++;
            return true;
        }

        /// <summary>El próximo carácter que no es un espacio, o \0 al final.</summary>
        private char Next()
        {
            while (Current() == ' ' || Current() == '\n' || Current() == '\r' || Current() == '\t') _at++;
            return Current();
        }

        private char Current()
        {
            return _at < _json.Length ? _json[_at] : '\0';
        }

        private FormatException Unexpected()
        {
            return new FormatException("El JSON no es válido en la posición " + _at);
        }
    }
}
