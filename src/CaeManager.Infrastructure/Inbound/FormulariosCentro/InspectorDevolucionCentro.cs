using CaeManager.Application.Common;
using CaeManager.Application.Inbound.FormulariosCentro;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.Inbound.FormulariosCentro;

internal sealed class InspectorDevolucionCentro : IInspectorDevolucionCentro
{
    public bool EsPdfLegible(byte[] contenido)
    {
        try
        {
            if (LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(contenido) is > 2000)
                return false;
            using var flujo = new MemoryStream(contenido, writable: false);
            using var documento = PdfReader.Open(flujo, PdfDocumentOpenMode.Import);
            return documento.PageCount is > 0 and <= 2000 && documento.Pages[0] is not null;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or OperationCanceledException))
        {
            return false;
        }
    }
}
