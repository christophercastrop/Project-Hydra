using System.Globalization;
using System.Resources;
using CaeManager.Application.Common;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Documentos;

internal static class EdicionDocumento
{
    private static readonly ResourceManager Textos = new(
        "CaeManager.Application.Documentos.Recursos.ErroresDocumento", typeof(EdicionDocumento).Assembly);

    public static string AvisoDestinoAmbiguo => Textos.GetString("DestinoAmbiguo")!;

    public static async Task<Error?> ComprobarGeneralAsync(
        Documento documento, IDocumentoRepository repositorio, CancellationToken cancellationToken)
    {
        if (documento.Destinatario is null
            && documento.Ambito is AmbitoAplicacion.Trabajador or AmbitoAplicacion.Empresa
            && await repositorio.HayEspecificoEnUsoAsync(documento.TipoDocumentoId, documento.TrabajadorId, documento.EmpresaId, cancellationToken))
            return Error.Crear("Documento.DestinoAmbiguo", AvisoDestinoAmbiguo);
        return null;
    }

    /// <summary>
    /// El error de una emisión posterior al día de negocio de hoy, o <c>null</c> si no lo es: la misma regla y el mismo
    /// texto que los validadores de Crear y Renovar, para los Commands cuya fecha no pasa por ellos.
    /// </summary>
    public static Error? EmisionFutura(DateOnly fechaEmision) =>
        fechaEmision > DiaDeNegocio.Hoy()
            ? Error.Crear("Documento.EmisionFutura", Textos.GetString("EmisionFutura")!)
            : null;

    /// <summary>
    /// El error de un Documento que vencería antes de emitirse, o <c>null</c> si las fechas son coherentes. Se comprueba
    /// con la vigencia ya resuelta, así que cubre la fecha escrita, la leída por la IA y la que ya tenía el Documento.
    /// </summary>
    public static Error? VencimientoAnteriorALaEmision(VigenciaDocumento vigencia, DateOnly fechaEmision) =>
        vigencia.FechaVencimiento is { } vencimiento && vencimiento < fechaEmision
            ? Error.Crear("Documento.VencimientoAnteriorALaEmision", string.Format(
                CultureInfo.CurrentCulture, Textos.GetString("VencimientoAnteriorALaEmision")!,
                vencimiento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture),
                fechaEmision.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)))
            : null;

    /// <summary>¿Venció antes del día de negocio de hoy? El día del vencimiento todavía vale.</summary>
    public static bool YaVencio(VigenciaDocumento vigencia) => vigencia.FechaVencimiento < DiaDeNegocio.Hoy();

    /// <summary>
    /// La vigencia con el plazo que tiene el tipo ahora, leído otra vez, o el error de quien no admite un Documento que ya
    /// habría vencido. Se llama justo antes de guardar y, si el alta se serializa, bajo el candado: la edición del tipo toma
    /// ese mismo candado, así que su plazo pudo confirmarse mientras se esperaba.
    /// </summary>
    public static async Task<Result<VigenciaDocumento>> VigenciaAlGuardarAsync(
        ITiposDocumentoQueryContext tipos, Guid tipoDocumentoId, DateOnly fechaEmision, DateOnly? fechaVencimientoManual,
        bool noCaduca, Error errorSiYaVencio, CancellationToken ct)
    {
        var plazo = await tipos.TiposDocumento.AsNoTracking()
            .Where(t => t.Id == tipoDocumentoId)
            .Select(t => new { t.AplicaVencimientoAutomatico, t.VigenciaMeses })
            .SingleAsync(ct);
        var vigencia = CalculadoraEstadoDocumento.ResolverVigencia(
            plazo.AplicaVencimientoAutomatico, plazo.VigenciaMeses, fechaEmision, fechaVencimientoManual, noCaduca);
        if (VencimientoAnteriorALaEmision(vigencia, fechaEmision) is { } fechasIncoherentes)
            return Result.Fallo<VigenciaDocumento>(fechasIncoherentes);
        return YaVencio(vigencia) ? Result.Fallo<VigenciaDocumento>(errorSiYaVencio) : Result.Exito(vigencia);
    }

    // La aceptación puede confirmarse mientras la edición espera el bloqueo del original.
    public static async Task<Error?> GuardarAsync(IUnitOfWork unidad, CancellationToken ct)
    {
        try
        {
            await unidad.SaveChangesAsync(ct);
            return null;
        }
        catch (DocumentoValidadoException)
        {
            return Error.Crear("Documento.EnUso", Textos.GetString("EnUso")!);
        }
    }
}
