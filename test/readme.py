"""Pasa los ejemplos del README a código que se compila y se ejecuta (ver Readme.cs).

    python test/readme.py salida http://127.0.0.1:8765

Escribe salida/Ejemplos.cs y salida/Ejemplos.vb. Los ejemplos quedan como están en el README, salvo
`new FacturearClient()`, que apunta al servidor de prueba. Un bloque que empieza con public o private va
dentro de una clase, el formulario o el controlador; los demás, dentro de un método.
"""
import re
import sys
from pathlib import Path

CSHARP = """using System;
using System.ComponentModel;
using System.IO;
using System.Web;
using System.Windows.Forms;
{usings}

public class Consola
{{
    private readonly FacturearClient api = {client};
    private readonly CreateInvoice datos = new CreateInvoice {{ ImpTotal = 1210.50m, ClientName = "Juan" }};
    private readonly int numeroDePedido = Environment.TickCount;
    private void Guardar(string id, string cae) {{ Console.WriteLine("Guardar " + id + " " + cae); }}
    private void GuardarClave(string clave) {{ Console.WriteLine("GuardarClave " + clave); }}
    private void Mostrar(string texto) {{ Console.WriteLine("Mostrar " + texto); }}
{methods}
}}

public class Formulario : Form
{{
    private readonly FacturearClient api = {client};
    private readonly int numeroDePedido = Environment.TickCount;
    private readonly BackgroundWorker trabajo = new BackgroundWorker();
    public readonly Button facturarButton = new Button();
    public readonly TextBox importeTextBox = new TextBox();
    public readonly Label resultadoLabel = new Label();

    public Formulario()
    {{
        Controls.AddRange(new Control[] {{ facturarButton, importeTextBox, resultadoLabel }});
        facturarButton.Click += facturarButton_Click;
        trabajo.DoWork += trabajo_DoWork;
        trabajo.RunWorkerCompleted += trabajo_RunWorkerCompleted;
    }}

{form}
}}

public class Aviso : IHttpHandler
{{
    public string Procesado = "";
    public bool IsReusable {{ get {{ return false; }} }}
    private void Procesar(string id) {{ Procesado = id; }}

{handler}
}}
"""

VISUAL_BASIC = """Option Strict On
Option Explicit On
Option Infer On
Imports System
Imports System.ComponentModel
Imports System.IO
Imports System.Web
Imports System.Windows.Forms
{usings}

Public Class Consola
    Private ReadOnly api As FacturearClient = {client}
    Private ReadOnly datos As New CreateInvoice With {{.ImpTotal = 1210.5D, .ClientName = "Juan"}}
    Private ReadOnly numeroDePedido As Integer = Environment.TickCount
    Private Sub Guardar(id As String, cae As String)
        Console.WriteLine("Guardar " & id & " " & cae)
    End Sub
    Private Sub GuardarClave(clave As String)
        Console.WriteLine("GuardarClave " & clave)
    End Sub
    Private Sub Mostrar(texto As String)
        Console.WriteLine("Mostrar " & texto)
    End Sub
{methods}
End Class

Public Class Formulario
    Inherits Form
    Private ReadOnly api As FacturearClient = {client}
    Private ReadOnly numeroDePedido As Integer = Environment.TickCount
    Private WithEvents trabajo As New BackgroundWorker()
    Public WithEvents facturarButton As New Button()
    Public ReadOnly importeTextBox As New TextBox()
    Public ReadOnly resultadoLabel As New Label()

    Public Sub New()
        Controls.AddRange(New Control() {{facturarButton, importeTextBox, resultadoLabel}})
    End Sub

{form}
End Class

Public Class Aviso
    Implements IHttpHandler
    Public Procesado As String = ""
    Public ReadOnly Property IsReusable As Boolean Implements IHttpHandler.IsReusable
        Get
            Return False
        End Get
    End Property
    Private Sub Procesar(id As String)
        Procesado = id
    End Sub

{handler}
End Class
"""


def convert(readme, language, template, using, method, client):
    parts = {"methods": [], "form": [], "handler": []}
    usings = set()
    blocks = re.findall(rf"^```{language}\n(.*?)^```", readme, re.S | re.M)
    for block in blocks:
        usings |= set(re.findall(rf"^{using} .*$", block, re.M))
        code = re.sub(rf"^{using} .*\n", "", block, flags=re.M)
        code = re.sub(r"(?i)\bnew FacturearClient\(\)", client, code).replace("As " + client, "As FacturearClient = " + client)
        if re.match(r"\s*(public|private) ", code, re.I):
            parts["handler" if "HttpContext" in code else "form"].append(code)
        else:
            parts["methods"].append(method % (len(parts["methods"]) + 1, code))
    assert len(parts["form"]) == len(parts["handler"]) == 1 and len(parts["methods"]) >= 4, blocks
    values = {name: "\n".join(code) for name, code in parts.items()}
    return len(blocks), template.format(usings="\n".join(sorted(usings)), client=client, **values)


def main():
    out, url = Path(sys.argv[1]), sys.argv[2]
    readme = (Path(__file__).parent.parent / "README.md").read_text(encoding="utf-8")
    csharp = convert(readme, "csharp", CSHARP, "using", "    public void Ejemplo%d()\n    {\n%s    }",
                     'new FacturearClient(new FacturearOptions { ApiKey = "test_sk_mock", BaseUrl = "%s" })' % url)
    basic = convert(readme, "vbnet", VISUAL_BASIC, "Imports", "    Public Sub Ejemplo%d()\n%s    End Sub",
                    'New FacturearClient(New FacturearOptions With {.ApiKey = "test_sk_mock", .BaseUrl = "%s"})' % url)
    assert csharp[0] == basic[0], "Cada ejemplo del README va en los dos lenguajes"
    out.mkdir(parents=True, exist_ok=True)
    # Con BOM: sin él, los compiladores viejos leen los acentos con la página de códigos de Windows
    (out / "Ejemplos.cs").write_text(csharp[1], encoding="utf-8-sig")
    (out / "Ejemplos.vb").write_text(basic[1], encoding="utf-8-sig")
    print(f"{csharp[0]} ejemplos en cada lenguaje")


main()
