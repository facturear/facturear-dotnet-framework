# facturear-dotnet-framework

SDK de [facture.ar](https://www.facture.ar) para .NET Framework 3.5, 4.0 y 4.5 o más nuevo, en C# y VB.NET: programas de escritorio (WinForms), WebForms y consola, desde Visual Studio 2010. Emite facturas electrónicas de ARCA (ex AFIP) con CAE: A, B, C, E y M, con sus notas de crédito y débito.

- Sin certificados ni WSAA en tu código: el CUIT se configura una vez en facture.ar.
- No duplica facturas: cada pedido lleva una `Idempotency-Key` y los reintentos usan la misma.
- Un solo archivo en C#, o una DLL para VB.NET. Sin NuGet y sin dependencias.
- Las pruebas en homologación son gratis y no tienen límite.

Si tu proyecto usa .NET Framework 4.7.2, .NET 8 o más nuevo, tenés la versión asíncrona en [facturear-dotnet](https://github.com/facturear/facturear-dotnet).

*In English: [below](#in-english).*

## Instalación

En C#, agregá el fuente a tu proyecto:

1. Bajá [el zip de la versión 0.1.0](https://github.com/facturear/facturear-dotnet-framework/archive/refs/tags/v0.1.0.zip) y descomprimilo.
2. Copiá `src/Facturear.cs` a la carpeta de tu proyecto.
3. En Visual Studio, usá Proyecto > Agregar elemento existente.

En VB.NET, que no acepta archivos de C#, usá la DLL:

1. Bajá [Facturear-dll.zip](https://github.com/facturear/facturear-dotnet-framework/releases/download/v0.1.0/Facturear-dll.zip). Antes de descomprimirlo, abrí sus propiedades y, si aparece, marcá Desbloquear: Windows puede negarse a cargar una DLL bajada de internet.
2. En Visual Studio, usá Proyecto > Agregar referencia > Examinar y elegí `Facturear.dll` de la carpeta `net35`, `net40` o `net45`, según la versión de tu proyecto.

La DLL también sirve en C#. Alcanza con .NET Framework 4 Client Profile, el que Visual Studio 2010 elige para los programas de escritorio.

La API pide TLS 1.2, y el SDK lo activa. La computadora donde corre el programa tiene que tener Windows 7 SP1 o más nuevo y .NET Framework 4.5 o más nuevo instalado, aunque tu proyecto apunte a 4.0. Windows 10 y 11 ya lo traen. Un proyecto 3.5 necesita .NET 3.5 con las actualizaciones de Windows. Si falta algo, el error lo dice.

Creá una API key en [facture.ar/app/api-keys](https://www.facture.ar/app/api-keys) y guardala en la variable de entorno `FACTUREAR_API_KEY`, o pasala con `new FacturearClient(clave)`. La clave define el entorno: con `test_sk_` las facturas son de prueba, sin valor fiscal; con `prod_sk_` son comprobantes reales. Emitir en producción por API necesita un [plan pago](https://www.facture.ar/precios).

## Emitir una factura

```csharp
using Facturear;

var api = new FacturearClient(); // lee FACTUREAR_API_KEY

var factura = api.Invoices.CreateAndWait(new CreateInvoice
{
    ImpTotal = 15000, // con centavos: 15000.50m
    Description = "Clase de guitarra",
});

Console.WriteLine("{0} {1}", factura.VoucherNumber, FacturearClient.CaeOf(factura).Code);
```

```vbnet
Imports Facturear

Dim api As New FacturearClient() ' lee FACTUREAR_API_KEY

' Con centavos: 15000.5D
Dim factura = api.Invoices.CreateAndWait(New CreateInvoice With {
    .ImpTotal = 15000,
    .Description = "Clase de guitarra"
})

Console.WriteLine("{0} {1}", factura.VoucherNumber, FacturearClient.CaeOf(factura).Code)
```

Solo `ImpTotal` es obligatorio: el tipo de comprobante, el punto de venta y el concepto salen de la configuración de tu CUIT. Los campos tienen los nombres de ARCA y están todos en la [referencia de la API](https://docs.facture.ar/es/api-reference/index).

Una Factura B a un DNI, con el IVA discriminado y envío por mail:

```csharp
api.Invoices.CreateAndWait(new CreateInvoice
{
    InvoiceType = InvoiceType.FacturaB,
    DocTipo = DocType.Dni,
    DocNro = 30111222,
    CondicionIVAReceptorId = 5,
    ClientName = "Juan Pérez",
    ImpNeto = 10000,
    ImpIVA = 2100,
    ImpTotal = 12100,
    Iva = new[] { new Iva { Id = IvaRate.Iva21, BaseImp = 10000, Importe = 2100 } },
    EmailTo = new[] { "cliente@example.com" },
});
```

```vbnet
api.Invoices.CreateAndWait(New CreateInvoice With {
    .InvoiceType = InvoiceType.FacturaB,
    .DocTipo = DocType.Dni,
    .DocNro = 30111222,
    .CondicionIVAReceptorId = 5,
    .ClientName = "Juan Pérez",
    .ImpNeto = 10000,
    .ImpIVA = 2100,
    .ImpTotal = 12100,
    .Iva = {New Iva With {.Id = IvaRate.Iva21, .BaseImp = 10000, .Importe = 2100}},
    .EmailTo = {"cliente@example.com"}
})
```

Los importes son `decimal`: la coma decimal de Windows no cambia lo que se manda. Las fechas van como texto, `fecha.ToString("yyyyMMdd")`.

### Desde un botón, sin congelar la ventana

`CreateAndWait` espera a ARCA hasta 60 segundos. En WinForms, llamalo desde un `BackgroundWorker` para que la ventana siga respondiendo. Arrastrá uno al formulario (acá se llama `trabajo`) y asociá sus eventos `DoWork` y `RunWorkerCompleted`:

```csharp
private void facturarButton_Click(object sender, EventArgs e)
{
    facturarButton.Enabled = false; // que no se pueda apretar dos veces
    trabajo.RunWorkerAsync(new CreateInvoice { ImpTotal = decimal.Parse(importeTextBox.Text), Description = "Venta" });
}

private void trabajo_DoWork(object sender, DoWorkEventArgs e)
{
    e.Result = api.Invoices.CreateAndWait((CreateInvoice)e.Argument, "pedido-" + numeroDePedido);
}

private void trabajo_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
{
    facturarButton.Enabled = true;
    if (e.Error != null) resultadoLabel.Text = e.Error.Message;
    else resultadoLabel.Text = "CAE " + FacturearClient.CaeOf((Invoice)e.Result).Code;
}
```

```vbnet
Private Sub facturarButton_Click(sender As Object, e As EventArgs) Handles facturarButton.Click
    facturarButton.Enabled = False ' que no se pueda apretar dos veces
    trabajo.RunWorkerAsync(New CreateInvoice With {.ImpTotal = Decimal.Parse(importeTextBox.Text), .Description = "Venta"})
End Sub

Private Sub trabajo_DoWork(sender As Object, e As DoWorkEventArgs) Handles trabajo.DoWork
    e.Result = api.Invoices.CreateAndWait(DirectCast(e.Argument, CreateInvoice), "pedido-" & numeroDePedido)
End Sub

Private Sub trabajo_RunWorkerCompleted(sender As Object, e As RunWorkerCompletedEventArgs) Handles trabajo.RunWorkerCompleted
    facturarButton.Enabled = True
    If e.Error IsNot Nothing Then
        resultadoLabel.Text = e.Error.Message
    Else
        resultadoLabel.Text = "CAE " & FacturearClient.CaeOf(DirectCast(e.Result, Invoice)).Code
    End If
End Sub
```

## Reintentar sin duplicar

El SDK reintenta solo los cortes, los `5xx` y los `429`, siempre con la misma clave. Si tu proceso se puede caer en el medio, usá una clave propia, por ejemplo el número de pedido, y repetí el mismo pedido con ella:

```csharp
api.Invoices.CreateAndWait(datos, idempotencyKey: "pedido-" + numeroDePedido);
```

```vbnet
api.Invoices.CreateAndWait(datos, idempotencyKey:="pedido-" & numeroDePedido)
```

## Errores

Todos heredan de `FacturearException`.

| Error | Qué pasó | Qué hacer |
| --- | --- | --- |
| `InvoiceRejectedException` | ARCA la rechazó. El motivo está en `Messages` | Corregila y mandala con una clave nueva |
| `BatchTimeoutException` | ARCA todavía no respondió | Seguí el lote con `api.Batches.Wait(error.BatchId)`. No la emitas de nuevo: puede salir autorizada |
| `ApiException` | La API no aceptó el pedido: `Status`, `Code`, `Message`, `Resolution` | Decidí según `Code` |
| `ConnectionException` | No hubo respuesta | Reintentá con `error.IdempotencyKey` |

Todos traen `IdempotencyKey` si el pedido llevaba una. Si `CreateAndWait` falla después de encolar la factura, reintentá con esa clave: con otra saldría una segunda.

```csharp
try
{
    var factura = api.Invoices.CreateAndWait(datos);
    Guardar(factura.Id, FacturearClient.CaeOf(factura).Code);
}
catch (InvoiceRejectedException error)
{
    Mostrar("ARCA la rechazó: " + error.Message);
}
catch (FacturearException error)
{
    GuardarClave(error.IdempotencyKey); // para reintentar con la misma
    Mostrar(error.Message);
}
```

```vbnet
Try
    Dim factura = api.Invoices.CreateAndWait(datos)
    Guardar(factura.Id, FacturearClient.CaeOf(factura).Code)
Catch ex As InvoiceRejectedException
    Mostrar("ARCA la rechazó: " & ex.Message)
Catch ex As FacturearException
    GuardarClave(ex.IdempotencyKey) ' para reintentar con la misma
    Mostrar(ex.Message)
End Try
```

## Todo lo que hace

Todos los métodos esperan la respuesta antes de volver.

| Método | Para qué |
| --- | --- |
| `Invoices.Create`, `CreateAndWait`, `CreateBatch` | Emitir una factura o hasta 500 juntas |
| `Invoices.List`, `Get`, `Pdf`, `Xml` | Buscar facturas y bajar el PDF o la respuesta de ARCA |
| `Invoices.Email` | Mandar el PDF por mail |
| `Invoices.Void`, `VoidAndWait` | Anular con una nota de crédito por el total |
| `Batches.Get`, `List`, `Add`, `Wait`, `RetryItem` | Seguir y completar lotes |
| `Webhooks.List`, `Create`, `Update`, `Delete` | Administrar avisos (con clave de producción) |
| `FacturearClient.VerifyWebhook` | Comprobar la firma de un aviso |

Buscar facturas y guardar un PDF:

```csharp
var pagina = api.Invoices.List(new ListInvoicesParams { Receptor = "Juan", Limit = 5 });
foreach (var factura in pagina.Invoices)
{
    Console.WriteLine("{0} {1} {2}", factura.VoucherNumber, factura.Amount, factura.FeCAEReq["clientName"]);
}
File.WriteAllBytes("factura.pdf", api.Invoices.Pdf(pagina.Invoices[0].Id));
```

```vbnet
Dim pagina = api.Invoices.List(New ListInvoicesParams With {.Receptor = "Juan", .Limit = 5})
For Each factura In pagina.Invoices
    Console.WriteLine("{0} {1} {2}", factura.VoucherNumber, factura.Amount, factura.FeCAEReq("clientName"))
Next
File.WriteAllBytes("factura.pdf", api.Invoices.Pdf(pagina.Invoices(0).Id))
```

Lo que viene como JSON, por ejemplo `FeCAEReq`, `FeCabResp` o los campos nuevos de `Extra`, es un `JsonValue`. Buscar un campo que no está devuelve un valor vacío, nunca `null`.

## Webhooks

`VerifyWebhook` necesita el cuerpo tal como llegó, antes de convertirlo de JSON. Con un controlador genérico de ASP.NET (`.ashx`):

```csharp
public void ProcessRequest(HttpContext context)
{
    var cuerpo = context.Request.BinaryRead(context.Request.TotalBytes);
    var secreto = Environment.GetEnvironmentVariable("FACTUREAR_WEBHOOK_SECRET");
    var aviso = FacturearClient.VerifyWebhook(cuerpo, context.Request.Headers["Facturear-Signature"], secreto);
    if (aviso.Event == WebhookEvent.InvoiceCompleted) Procesar(aviso.Extra["invoice"]["id"].ToString());
}
```

```vbnet
Public Sub ProcessRequest(context As HttpContext) Implements IHttpHandler.ProcessRequest
    Dim cuerpo = context.Request.BinaryRead(context.Request.TotalBytes)
    Dim secreto = Environment.GetEnvironmentVariable("FACTUREAR_WEBHOOK_SECRET")
    Dim aviso = FacturearClient.VerifyWebhook(cuerpo, context.Request.Headers("Facturear-Signature"), secreto)
    If aviso.Event = WebhookEvent.InvoiceCompleted Then Procesar(aviso.Extra("invoice")("id").ToString())
End Sub
```

Un programa de escritorio no recibe webhooks: seguí el lote con `Batches.Wait`.

## In English

.NET Framework SDK (3.5, 4.0, 4.5 and newer; C# and VB.NET; Visual Studio 2010 and newer) for [facture.ar](https://www.facture.ar): issue Argentine electronic invoices (ARCA, formerly AFIP) and get the CAE, without handling WSAA certificates. One C# file to add to your project, or a DLL for VB.NET, with no dependencies. Create a free test key at [facture.ar/app/api-keys](https://www.facture.ar/app/api-keys), set `FACTUREAR_API_KEY` and call `api.Invoices.CreateAndWait(new CreateInvoice { ImpTotal = 15000 })`. Retries reuse the same `Idempotency-Key`, so a network failure never issues the same invoice twice. Test keys run in ARCA homologation, free and without limits; production keys issue real vouchers.

## Más

- [Otros lenguajes](https://github.com/facturear)
- [Facturar desde Claude, ChatGPT o Cursor (MCP)](https://github.com/facturear/facturear-mcp)
- [Documentación](https://docs.facture.ar) y [OpenAPI](https://www.facture.ar/openapi.json)
- Ayuda: [facture.ar/soporte](https://www.facture.ar/soporte)

## Desarrollo

Con Python 3 y el SDK de .NET 10 o más nuevo:

```bash
python test/mock_server.py    # imita la API; no emite nada
dotnet build test/Tests.csproj -c Release
test\bin\Release\net40\Tests.exe
```

Esto es lo que corre en GitHub Actions, en un Windows actual, en 32 y en 64 bits y con coma decimal:

- Las pruebas, con la DLL para 3.5 en .NET Framework 3.5 y con las de 4.0 y 4.5 en .NET Framework 4.8. También con el fuente en .NET 10, sin cambios, en 64 bits.
- El fuente y las pruebas compilados con el compilador de .NET Framework 4 que viene con Windows, limitado a C# 4, el lenguaje de Visual Studio 2010.
- Los ejemplos de este README, en C# y en VB.NET, compilados igual y ejecutados.
- Un GET al endpoint público de facture.ar, con TLS 1.2 y el certificado comprobado, desde un programa para 3.5 y otro para 4.0.

**No se probó en Windows 7 ni en Windows 8, ni con Visual Studio 2010.** Si algo falla ahí, [avisanos](https://github.com/facturear/facturear-dotnet-framework/issues).

`Facturear.cs` está en UTF-8 con BOM y fin de línea de Windows: sin el BOM, los compiladores viejos rompen los acentos de los mensajes.

Licencia MIT.
