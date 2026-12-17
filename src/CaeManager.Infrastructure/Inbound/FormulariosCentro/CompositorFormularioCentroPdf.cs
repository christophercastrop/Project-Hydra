using CaeManager.Application.Common;
using CaeManager.Application.Inbound.FormulariosCentro;
using CaeManager.Domain.Plantillas;
using CaeManager.Infrastructure.Plantillas;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace CaeManager.Infrastructure.Inbound.FormulariosCentro;

/// <summary>Compone en memoria sobre el PDF revisado. No lee rutas ni conserva copias o valores entre generaciones.</summary>
internal sealed class CompositorFormularioCentroPdf(IRellenadorPlantillaPdfService motor) : ICompositorFormularioCentroPdf
{
    public ResultadoRellenoPlantilla Componer(byte[] original, FormatoOrigenPlantilla formato,
        IReadOnlyList<ElementoRellenoPlantilla> elementos, IReadOnlySet<Guid> abiertos,
        int? paginaTabla, int repeticiones, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (repeticiones is < 1 or > 200 || paginaTabla is null && repeticiones != 1
            || paginaTabla.HasValue && formato != FormatoOrigenPlantilla.PdfVisual
            || formato is not (FormatoOrigenPlantilla.PdfVisual or FormatoOrigenPlantilla.PdfConCampos)
            || LectorRecuentoPaginasPdfSinAbrir.IntentarLeerRecuentoDePaginasSinAbrir(original) is > 2000)
            throw new InvalidOperationException("Formato o paginación no admitidos.");

        using var entrada = new MemoryStream(original, writable: false);
        using var documento = PdfReader.Open(entrada, PdfDocumentOpenMode.Import);
        var paginas = documento.PageCount;
        if (paginas is < 1 or > 2000 || paginas + repeticiones - 1 > 2000
            || paginaTabla is < 1 || paginaTabla > paginas || elementos.Any(e => e.Pagina < 1 || e.Pagina > paginas + repeticiones - 1))
            throw new InvalidOperationException("El formulario contiene una referencia de página no válida.");

        if (formato == FormatoOrigenPlantilla.PdfConCampos)
        {
            var campos = elementos.ToList();
            if (campos.Any(c => string.IsNullOrWhiteSpace(c.NombreCampoAcroForm))
                || campos.Select(c => c.NombreCampoAcroForm).Distinct(StringComparer.Ordinal).Count() != campos.Count)
                throw new InvalidOperationException("Cada dato debe corresponder a un campo distinto del PDF.");
            // Una plantilla no puede arrastrar valores, apariencias de texto o campos ocultos de una copia previa.
            if (!documento.Internals.Catalog.Elements.ContainsKey("/AcroForm")
                || documento.AcroForm.Elements.ContainsKey("/XFA") || documento.AcroForm.Fields.Count != campos.Count)
                throw new InvalidOperationException("Se requiere un formulario plano de campos completamente mapeados.");
            foreach (var nombre in campos.Select(c => c.NombreCampoAcroForm!))
            {
                var previo = documento.AcroForm.Fields[nombre];
                if (previo is null || previo.HasKids || previo.Elements.ContainsKey("/V") || previo.Elements.ContainsKey("/DV")
                    || previo.Elements.ContainsKey("/RV") || previo.Elements.ContainsKey("/AA")
                    || previo.Elements.ContainsKey("/AP") && previo is not PdfSharp.Pdf.AcroForms.PdfCheckBoxField)
                    throw new InvalidOperationException("La plantilla contiene un campo no admitido o ya rellenado.");
            }
            var relleno = motor.Rellenar(original, formato, elementos);
            using var flujo = new MemoryStream(relleno.Pdf);
            using var editable = PdfReader.Open(flujo, PdfDocumentOpenMode.Modify);
            var porNombre = campos.ToDictionary(c => c.NombreCampoAcroForm!, StringComparer.Ordinal);
            var vistos = new HashSet<string>(StringComparer.Ordinal);
            RecorridoCamposAcroFormSeguro.Recorrer(editable.AcroForm.Fields, campo =>
            {
                if (string.IsNullOrEmpty(campo.Name) || !porNombre.TryGetValue(campo.Name, out var elemento))
                    return;
                if (!vistos.Add(campo.Name))
                    throw new InvalidOperationException("El nombre de campo es ambiguo.");
                if (!abiertos.Contains(elemento.ElementoId) && elemento.Tipo != TipoElementoPlantilla.Firma)
                    campo.Elements.SetInteger("/Ff", campo.Elements.GetInteger("/Ff") | 1);
            });
            if (vistos.Count != campos.Count)
                throw new InvalidOperationException("El PDF no contiene todos los campos configurados.");
            return relleno with { Pdf = Guardar(editable) };
        }

        if (documento.Internals.Catalog.Elements.ContainsKey("/AcroForm"))
            throw new InvalidOperationException("La plantilla visual debe ser un PDF plano.");
        var fuente = RellenadorPlantillaPdfService.FuenteVisual();
        using var medidas = XGraphics.CreateMeasureContext(new XSize(1, 1), XGraphicsUnit.Point, XPageDirection.Downwards, documento.RenderEvents);
        var banda = new List<ElementoRellenoPlantilla>();
        foreach (var grupo in elementos.GroupBy(e => e.Pagina))
        {
            ct.ThrowIfCancellationRequested();
            var indice = paginaTabla is { } p && grupo.Key >= p ? Math.Max(p, grupo.Key - repeticiones + 1) : grupo.Key;
            var pagina = documento.Pages[indice - 1];
            banda.Clear();
            foreach (var e in grupo.OrderBy(e => e.Y))
            {
                if (e.X + e.Ancho > pagina.Width.Point || e.Y + e.Alto > pagina.Height.Point)
                    throw new InvalidOperationException("Una casilla queda fuera de su página.");
                banda.RemoveAll(anterior => anterior.Y + anterior.Alto <= e.Y);
                if (banda.Any(anterior => anterior.X < e.X + e.Ancho && e.X < anterior.X + anterior.Ancho))
                    throw new InvalidOperationException("Dos casillas se solapan en la página.");
                banda.Add(e);
                if (e.Tipo == TipoElementoPlantilla.Firma)
                    continue;
                var texto = e.Tipo == TipoElementoPlantilla.Checkbox || string.IsNullOrEmpty(e.Valor) ? "X" : e.Valor;
                var espacio = medidas.MeasureString(texto, fuente);
                if (texto.Any(char.IsControl) || espacio.Height > e.Alto || espacio.Width > e.Ancho)
                    throw new InvalidOperationException("El dato no cabe en la casilla configurada.");
            }
        }

        if (repeticiones == 1)
            return motor.Rellenar(original, formato, elementos);
        using var ampliado = new PdfDocument();
        for (var i = 0; i < paginas; i++)
        {
            var veces = i + 1 == paginaTabla ? repeticiones : 1;
            for (var copia = 0; copia < veces; copia++)
            {
                ct.ThrowIfCancellationRequested();
                ampliado.AddPage(documento.Pages[i]);
            }
        }
        return motor.Rellenar(Guardar(ampliado), formato, elementos);
    }

    private static byte[] Guardar(PdfDocument documento)
    {
        using var salida = new MemoryStream();
        documento.Save(salida);
        return salida.ToArray();
    }
}
