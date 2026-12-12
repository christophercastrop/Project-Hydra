using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Common;
using ModalidadAcuseInformacion = CaeManager.Domain.Inbound.InformacionCentro.ModalidadAcuseInformacion;
using TipoInformacionCentro = CaeManager.Domain.Inbound.InformacionCentro.TipoInformacionCentro;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using CaeManager.Web.Features.Inbound.InformacionDelCentro.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.InformacionDelCentro;

/// <summary>
/// «Información del Centro» del Tenant TCE con datos reales (B-29, PR 3): lee <see cref="ObtenerInformacionCentroQuery"/> y
/// <see cref="ObtenerCentrosParaPublicarInformacionQuery"/>, y publica con <see cref="PublicarInformacionCentroCommand"/> y
/// <see cref="PublicarVersionInformacionCentroCommand"/>. Los textos salen de la maqueta (FichaCentro, tarjeta 15) con el recorte
/// que Chris aceptó el 2026-12-10, localizados en <see cref="TextosInformacionDelCentro"/>: sin bloqueo CA-8, sin traslado a los
/// Trabajadores (Q-21) y sin aviso por correo. Solo cuentan las Empresas contratistas a las que hoy se les pide el acuse
/// (<see cref="AcuseEmpresaContratistaDto.Esperada"/>).
/// </summary>
public sealed class InformacionDelCentroConBackend(
    IMediator mediator, IStringLocalizer<TextosContratosAcceso> textos, IStringLocalizer<TextosInformacionDelCentro> textosInformacion)
    : IInformacionDelCentro
{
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

    // Por una petición de Inbound, la misma frontera que el Command: el selector del Núcleo corre con el ámbito de Inbound
    // cerrado y no da Centros al Gestor CAE de un Operador CAE externo con papel Inbound (Codex, ronda 1).
    public async Task<CentrosParaPublicar?> CentrosAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var centros = await mediator.Send(new ObtenerCentrosParaPublicarInformacionQuery(), cancellationToken);
            return centros is null
                ? CentrosParaPublicar.SinPublicacion
                : new CentrosParaPublicar(true, centros.Select(c => new CentroInformacion(c.Id, c.Nombre))
                    .OrderBy(c => c.Nombre, StringComparer.CurrentCultureIgnoreCase).ToList());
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
            centroId, nombre.Trim(), TipoDominio(tipo), ModalidadDominio(modalidad),
            archivo.Contenido, archivo.Nombre, archivo.ReservaGuardado), cancellationToken);

    public Task<ResultadoPublicacion> PublicarVersionAsync(
        Guid documentoId, Guid token, ArchivoInformacion archivo, string cambio, CancellationToken cancellationToken = default) =>
        EnviarAsync(new PublicarVersionInformacionCentroCommand(
            documentoId, archivo.Contenido, archivo.Nombre, cambio.Trim(), token, archivo.ReservaGuardado), cancellationToken);

    private async Task<ResultadoPublicacion> EnviarAsync(IRequest<Result<Guid>> comando, CancellationToken cancellationToken)
    {
        try
        {
            var resultado = await mediator.Send(comando, cancellationToken);
            return resultado.EsExitoso
                ? ResultadoPublicacion.Publicada(resultado.Valor)
                : new ResultadoPublicacion(string.IsNullOrWhiteSpace(resultado.Error.Mensaje)
                    ? textosInformacion["ErrorGuardar"].Value
                    : resultado.Error.Mensaje);
        }
        catch (CaeManager.Application.Common.PresupuestoMemoriaAgotadoException)
        {
            // Saturación transitoria del presupuesto de memoria: se dice como tal, para reintentar en unos segundos.
            return new ResultadoPublicacion(CaeManager.Application.Common.PresupuestoMemoriaAgotadoException.MensajeUsuario);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ResultadoPublicacion(textosInformacion["ErrorGuardar"].Value);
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
                string.IsNullOrWhiteSpace(v.Cambio) ? textosInformacion["PrimeraVersion"].Value : v.Cambio, v.Id))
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
        var sinFirmante = textosInformacion["SinFirmante"].Value;
        if (e.AcusadoEnUtc is { } acusado)
        {
            var fecha = MascaraFecha.Formatear(DiaDeNegocio.De(acusado));
            var quien = e.FirmanteNombre is { Length: > 0 } nombre
                ? textosInformacion[firmado ? "QuienFirmo" : "QuienLeyo",
                    string.IsNullOrWhiteSpace(e.FirmanteCargo) ? nombre : $"{nombre}, {e.FirmanteCargo}", fecha].Value
                : string.Empty;
            return new AcuseEmpresaContratista(empresa, true, textosInformacion[firmado ? "EstadoFirmado" : "EstadoLeido", fecha].Value, quien);
        }

        var estado = hayVersionesAnteriores
            ? textosInformacion["AcusePendienteVence", MascaraFecha.Formatear(vence)].Value
            : textosInformacion[firmado ? "SinFirmar" : "SinLeer"].Value;
        return new AcuseEmpresaContratista(empresa, false, estado, sinFirmante);
    }

    /// <summary>La etiqueta de cada tipo, de la maqueta; «Otra instrucción» es InstruccionesTitular (decisión del 2026-12-10).</summary>
    private string Etiqueta(TipoInformacionCentro tipo) => textosInformacion[tipo switch
    {
        TipoInformacionCentro.InformacionRiesgos => "TipoRiesgos",
        TipoInformacionCentro.MedidasEmergencia => "TipoEmergencia",
        _ => "TipoOtra",
    }].Value;
    public static TipoInformacionCentro TipoDominio(TipoInformacion tipo) => tipo switch
    {
        TipoInformacion.InformacionRiesgos => TipoInformacionCentro.InformacionRiesgos,
        TipoInformacion.MedidasEmergencia => TipoInformacionCentro.MedidasEmergencia,
        _ => TipoInformacionCentro.InstruccionesTitular,
    };

    private static ModalidadAcuseInformacion ModalidadDominio(ModalidadInformacion modalidad) =>
        modalidad == ModalidadInformacion.Firmado ? ModalidadAcuseInformacion.Firmado : ModalidadAcuseInformacion.Leido;
}
