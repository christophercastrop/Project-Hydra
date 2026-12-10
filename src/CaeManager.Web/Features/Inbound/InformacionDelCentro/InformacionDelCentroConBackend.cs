using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Common;
using ModalidadAcuseInformacion = CaeManager.Domain.Inbound.InformacionCentro.ModalidadAcuseInformacion;
using TipoInformacionCentro = CaeManager.Domain.Inbound.InformacionCentro.TipoInformacionCentro;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.InformacionDelCentro;

/// <summary>
/// «Información del Centro» del Tenant TCE con datos reales (B-29, PR 3): lee <see cref="ObtenerInformacionCentroQuery"/> y
/// publica con <see cref="PublicarInformacionCentroCommand"/> y <see cref="PublicarVersionInformacionCentroCommand"/>. Los
/// textos salen de la maqueta (FichaCentro, tarjeta 15) con el recorte que Chris aceptó el 2026-12-10: sin bloqueo CA-8, sin
/// traslado a los Trabajadores (Q-21) y sin aviso por correo. Solo cuentan las Empresas contratistas a las que hoy se les
/// pide el acuse (<see cref="AcuseEmpresaContratistaDto.Esperada"/>).
/// </summary>
public sealed class InformacionDelCentroConBackend(IMediator mediator, IStringLocalizer<TextosContratosAcceso> textos) : IInformacionDelCentro
{
    internal const string ErrorGenerico = "No pudimos guardar los cambios. Intenta nuevamente en unos segundos.";

    public async Task<IReadOnlyList<DocumentoInformacionCentro>?> ListarAsync(Guid? centroId, CancellationToken cancellationToken = default)
    {
        try
        {
            var documentos = await mediator.Send(new ObtenerInformacionCentroQuery(centroId), cancellationToken);
            return documentos.Select(Mapear).ToList();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<CentroInformacion>?> CentrosAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var centros = await mediator.Send(new ObtenerCentrosParaSelectorQuery(), cancellationToken);
            return centros.Select(c => new CentroInformacion(c.Id, c.Nombre))
                .OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public Task<ResultadoPublicacion> PublicarAsync(
        Guid centroId, string nombre, TipoInformacion tipo, ModalidadInformacion modalidad, ArchivoInformacion archivo,
        CancellationToken cancellationToken = default) =>
        EnviarAsync(new PublicarInformacionCentroCommand(
            centroId, nombre.Trim(), TipoDominio(tipo), ModalidadDominio(modalidad), archivo.Contenido, archivo.Nombre), cancellationToken);

    public Task<ResultadoPublicacion> PublicarVersionAsync(
        Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default) =>
        EnviarAsync(new PublicarVersionInformacionCentroCommand(documentoId, archivo.Contenido, archivo.Nombre, cambio.Trim(), token),
            cancellationToken);

    private async Task<ResultadoPublicacion> EnviarAsync(IRequest<Result<Guid>> comando, CancellationToken cancellationToken)
    {
        try
        {
            var resultado = await mediator.Send(comando, cancellationToken);
            return resultado.EsExitoso
                ? ResultadoPublicacion.Publicada(resultado.Valor)
                : new ResultadoPublicacion(string.IsNullOrWhiteSpace(resultado.Error.Mensaje) ? ErrorGenerico : resultado.Error.Mensaje);
        }
        catch (CaeManager.Application.Common.PresupuestoMemoriaAgotadoException)
        {
            // Saturación transitoria del presupuesto de memoria: se dice como tal, para reintentar en unos segundos.
            return new ResultadoPublicacion(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ResultadoPublicacion(ErrorGenerico);
        }
    }

    private DocumentoInformacionCentro Mapear(InformacionCentroDto d)
    {
        var firmado = d.Modalidad == ModalidadAcuseInformacion.Firmado;
        var vigente = d.Vigente;
        var hayVersionesAnteriores = d.Versiones.Count > 1;
        var empresas = d.Empresas.Where(e => e.Esperada)
            .Select(e => Acuse(e, firmado, hayVersionesAnteriores, vigente.PlazoAcuseHasta))
            .OrderBy(e => e.AlDia).ThenBy(e => e.Empresa, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var versiones = d.Versiones
            .Select(v => new VersionInformacion($"v{v.Numero}", DiaDeNegocio.De(v.PublicadaEnUtc),
                string.IsNullOrWhiteSpace(v.Cambio) ? "Primera versión" : v.Cambio))
            .ToList();

        return new DocumentoInformacionCentro(
            d.DocumentoId, d.CentroId, d.Centro, d.Nombre, Etiqueta(d.Tipo),
            firmado ? ModalidadInformacion.Firmado : ModalidadInformacion.Leido,
            $"v{vigente.Numero}", DiaDeNegocio.De(vigente.PublicadaEnUtc), empresas, versiones, d.Version, vigente.Numero);
    }

    // Estado y «quién» de la maqueta (FichaCentro, renderVals), sin el bloqueo CA-8 ni el traslado (decisión del 2026-12-10).
    private AcuseEmpresaContratista Acuse(AcuseEmpresaContratistaDto e, bool firmado, bool hayVersionesAnteriores, DateOnly vence)
    {
        var empresa = e.EmpresaContratista ?? textos["EmpresaNoDisponible"].Value;
        if (e.AcusadoEnUtc is { } acusado)
        {
            var fecha = MascaraFecha.Formatear(DiaDeNegocio.De(acusado));
            var quien = e.FirmanteNombre is { Length: > 0 } nombre
                ? $"{(firmado ? "Firmó" : "Leyó")} {nombre}{(string.IsNullOrWhiteSpace(e.FirmanteCargo) ? string.Empty : $", {e.FirmanteCargo}")} · {fecha}"
                : string.Empty;
            return new AcuseEmpresaContratista(empresa, true, $"{(firmado ? "Firmado" : "Leído")} {fecha}", quien);
        }

        var estado = hayVersionesAnteriores
            ? $"Acuse pendiente · vence el {MascaraFecha.Formatear(vence)}"
            : (firmado ? "Sin firmar" : "Sin leer");
        return new AcuseEmpresaContratista(empresa, false, estado, "No consta nombre ni cargo");
    }

    /// <summary>La etiqueta de cada tipo, de la maqueta; «Otra instrucción» es InstruccionesTitular (decisión del 2026-12-10).</summary>
    public static string Etiqueta(TipoInformacionCentro tipo) => tipo switch
    {
        TipoInformacionCentro.InformacionRiesgos => "Información de riesgos",
        TipoInformacionCentro.MedidasEmergencia => "Medidas de emergencia",
        _ => "Otra instrucción",
    };

    public static TipoInformacionCentro TipoDominio(TipoInformacion tipo) => tipo switch
    {
        TipoInformacion.InformacionRiesgos => TipoInformacionCentro.InformacionRiesgos,
        TipoInformacion.MedidasEmergencia => TipoInformacionCentro.MedidasEmergencia,
        _ => TipoInformacionCentro.InstruccionesTitular,
    };

    private static ModalidadAcuseInformacion ModalidadDominio(ModalidadInformacion modalidad) =>
        modalidad == ModalidadInformacion.Firmado ? ModalidadAcuseInformacion.Firmado : ModalidadAcuseInformacion.Leido;
}
