// Ejecuta los ejemplos del README, ya compilados: Readme.exe EjemplosCs.dll
// Los del README solo hablan con el servidor de prueba. Ver readme.py.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web;
using System.Web.Hosting;
using System.Windows.Forms;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        Thread.CurrentThread.CurrentCulture = new CultureInfo("es-AR");
        try
        {
            Assembly examples = Assembly.LoadFrom(args[0]);
            Console(examples);
            Webhook(examples);
            if (args.Length > 1 && args[1] == "--sin-ventanas") System.Console.WriteLine("El formulario se compila pero no se ejecuta");
            else Window(examples);
            System.Console.WriteLine("{0}: bien", args[0]);
            return 0;
        }
        catch (Exception e)
        {
            System.Console.WriteLine(e);
            return 1;
        }
    }

    private static void Console(Assembly examples)
    {
        Type type = examples.GetType("Consola", true);
        object instance = Activator.CreateInstance(type);
        TextWriter original = System.Console.Out;
        var output = new StringWriter();
        int count = 0;
        System.Console.SetOut(output);
        try
        {
            foreach (MethodInfo method in type.GetMethods())
            {
                if (!method.Name.StartsWith("Ejemplo")) continue;
                method.Invoke(instance, null);
                count++;
            }
        }
        finally
        {
            System.Console.SetOut(original);
            System.Console.Write(output);
        }
        True(count >= 4, count + " ejemplos");
        True(output.ToString().Contains(" 75123456789012"), "falta el CAE");
        True(output.ToString().Contains("Guardar inv_"), "falta la factura guardada");
        True(output.ToString().Contains(" 1210,5 Juan"), "falta el listado");
        True(File.ReadAllText("factura.pdf").StartsWith("%PDF-"), "falta el PDF");
    }

    private static void Window(Assembly examples)
    {
        Type type = examples.GetType("Formulario", true);
        using (var form = (Form)Activator.CreateInstance(type))
        {
            var label = (Label)type.GetField("resultadoLabel").GetValue(form);
            // En VB, un campo WithEvents se ve como propiedad
            FieldInfo field = type.GetField("facturarButton");
            var button = (Button)(field != null ? field.GetValue(form) : type.GetProperty("facturarButton").GetValue(form, null));
            ((TextBox)type.GetField("importeTextBox").GetValue(form)).Text = "15000,50";
            form.Show();
            button.PerformClick();
            True(!button.Enabled, "el botón sigue habilitado");
            for (int i = 0; label.Text.Length == 0 && i < 2000; i++)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            System.Console.WriteLine("Formulario: {0}", label.Text);
            True(label.Text == "CAE 75123456789012" && button.Enabled, "el formulario no terminó");
        }
    }

    private static void Webhook(Assembly examples)
    {
        Type type = examples.GetType("Aviso", true);
        object handler = Activator.CreateInstance(type);
        const string Secret = "whsec_test";
        Environment.SetEnvironmentVariable("FACTUREAR_WEBHOOK_SECRET", Secret);
        byte[] body = Encoding.UTF8.GetBytes("{\"id\":\"evt_1\",\"event\":\"invoice.completed\",\"invoice\":{\"id\":\"inv_1\",\"nota\":\"\u00F1\"}}");
        var time = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
        var signed = new List<byte>(Encoding.ASCII.GetBytes(time + "."));
        signed.AddRange(body);
        string signature = "t=" + time + ",v1=" + BitConverter.ToString(new HMACSHA256(Encoding.UTF8.GetBytes(Secret)).ComputeHash(signed.ToArray())).Replace("-", "").ToLowerInvariant();
        ((IHttpHandler)handler).ProcessRequest(new HttpContext(new Request(body, signature)));
        System.Console.WriteLine("Aviso: {0}", type.GetField("Procesado").GetValue(handler));
        True((string)type.GetField("Procesado").GetValue(handler) == "inv_1", "el aviso no se procesó");
    }

    private static void True(bool condition, string problem)
    {
        if (!condition) throw new Exception(problem);
    }

    /// <summary>Un POST de facture.ar, como se lo pasaría IIS a ASP.NET.</summary>
    private sealed class Request : SimpleWorkerRequest
    {
        private readonly byte[] _body;
        private readonly string _signature;

        public Request(byte[] body, string signature)
            : base("/", Path.GetTempPath(), "Aviso.ashx", "", new StringWriter())
        {
            _body = body;
            _signature = signature;
        }

        public override string GetHttpVerbName()
        {
            return "POST";
        }

        public override string GetKnownRequestHeader(int index)
        {
            if (index == HeaderContentLength) return _body.Length.ToString(CultureInfo.InvariantCulture);
            return index == HeaderContentType ? "application/json" : null;
        }

        public override string[][] GetUnknownRequestHeaders()
        {
            return new[] { new[] { "Facturear-Signature", _signature } };
        }

        public override byte[] GetPreloadedEntityBody()
        {
            return _body;
        }

        public override bool IsEntireEntityBodyIsPreloaded()
        {
            return true;
        }
    }
}
