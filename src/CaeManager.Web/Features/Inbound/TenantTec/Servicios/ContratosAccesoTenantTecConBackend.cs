using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirContratoAccesoTec;
using CaeManager.Application.Inbound.ConsentimientoLectura.Commands.DecidirTenantTce;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using MediatR;
using Microsoft.Extensions.Localization;

namespace CaeManager.Web.Features.Inbound.TenantTec.Servicios;

/// <summary>
/// «Contratos de acceso» de la Empresa contratista con datos reales: la lista sale de <see cref="ObtenerQuienLeeQuery"/>
/// (cada Tenant TCE vinculado, la confirmación del par y sus contratos), confirmar al Cliente es
/// <see cref="DecidirTenantTceCommand"/> y aceptar un contrato, <see cref="DecidirContratoAccesoTecCommand"/>. La autoridad
/// (solo un Administrador con cuenta propia del Tenant TEC) la deciden los handlers; aquí solo se traduce.
/// </summary>
public sealed class ContratosAccesoTenantTecConBackend(IMediator mediator, IStringLocalizer<TextosInboundTenantTec> textos)
    : IContratosAccesoTenantTec
{
    /// <summary>Motivo de negocio de cada fallo, con su texto. Un código que no está aquí cae al mensaje genérico de la página.</summary>
    private static readonly IReadOnlyDictionary<string, string> ClavePorCodigo = new Dictionary<string, string>
    {
        [DecisionesTenantTecErrores.ContratoNoEncontrado.Codigo] = "McErrorNoEncontrado",
        [DecisionesTenantTecErrores.PropiaActividadPendiente.Codigo] = "McActividadPendiente",
        [DecisionesTenantTecErrores.ContratoNoPendiente.Codigo] = "McErrorNoPendiente",
        [DecisionesTenantTecErrores.YaDecidido.Codigo] = "McErrorYaConfirmado",
        [DecisionesTenantTecErrores.DecididoALaVez.Codigo] = "McErrorALaVez",
        // Regla n.º 2 (R1-05): el par Tenant TEC–Tenant TCE se rechazó con la vista abierta. El mismo texto que la fila con el
        // par rechazado («Cliente declinado», etiqueta heredada de la pantalla).
        [DecisionesTenantTecErrores.ConfirmaAntesAlCliente.Codigo] = "McConfirmaAntes",
        // Solo lo devuelve confirmar al Cliente: habla del Cliente, no de un contrato.
        [ConsentimientoLecturaErrores.SinContratoVinculado.Codigo] = "McErrorClienteSinContrato",
        // Sesión Privilegiada o impersonación: no se decide en nombre de otro. No es «otra organización» ni deja la lista en
        // solo lectura: depende de la sesión, no de la cuenta.
        [DecisionesTenantTecErrores.SinActuarEnNombreDeOtro.Codigo] = "McErrorEnNombreDeOtro",
    };

    /// <summary>
    /// Fallos que dicen que la cuenta de quien mira no puede decidir (no es Administrador con cuenta propia de la Empresa
    /// contratista): la pantalla pasa a solo lectura con el aviso de 1.5 y el toast lleva un texto breve propio.
    /// </summary>
    private static readonly HashSet<string> CodigosSinPermiso =
    [
        AutorizacionLecturaAutoridad.SoloAdministrador.Codigo,
        DecisionesTenantTecErrores.SoloAdministradorConCuentaPropia.Codigo,
    ];

    public async Task<PanoramaContratosTec?> ObtenerAsync(CancellationToken ct = default)
    {
        var panorama = await mediator.Send(new ObtenerQuienLeeQuery(), ct);
        if (panorama is null)
            return null;

        var clientes = panorama.TenantsTce
            .Where(t => t.Contratos.Count > 0)
            .Select(t => new ClienteContratosTec(
                t.TenantTceId,
                t.Nombre ?? textos["QlClienteSinNombre"].Value,
                t.Confirmacion switch
                {
                    EstadoConfirmacionPar.Confirmado => ConfirmacionClienteTec.Confirmado,
                    EstadoConfirmacionPar.Rechazado => ConfirmacionClienteTec.Declinado,
                    _ => ConfirmacionClienteTec.SinConfirmar,
                },
                t.Contratos
                    .Select(c => new ContratoAccesoTec(
                        c.ContratoAccesoId, c.CentroNombre ?? textos["McCentroSinNombre"].Value, Traducir(c.Estado), c.FechaInicio, c.FechaFin))
                    .ToList()))
            .ToList();
        return new PanoramaContratosTec(clientes, panorama.TieneCuentaPropiaAdministradora);
    }

    public async Task<RespuestaDecisionTec> ConfirmarClienteAsync(Guid tenantTceId, CancellationToken ct = default)
    {
        var resultado = await mediator.Send(new DecidirTenantTceCommand(tenantTceId, Confirmar: true), ct);
        return resultado.EsExitoso
            ? new RespuestaDecisionTec(ResultadoAccionTec.Hecho, ContratosAceptados: resultado.Valor.ContratosAceptados)
            : Fallo(resultado.Error);
    }

    public async Task<RespuestaDecisionTec> AceptarContratoAsync(Guid contratoAccesoId, CancellationToken ct = default)
    {
        var resultado = await mediator.Send(new DecidirContratoAccesoTecCommand(contratoAccesoId, DecisionContratoTec.Aceptar), ct);
        return resultado.EsExitoso ? new RespuestaDecisionTec(ResultadoAccionTec.Hecho) : Fallo(resultado.Error);
    }

    private RespuestaDecisionTec Fallo(Error error) => CodigosSinPermiso.Contains(error.Codigo)
        ? new RespuestaDecisionTec(ResultadoAccionTec.Error, textos["McErrorSinPermiso"].Value, SinPermisoParaDecidir: true)
        : new RespuestaDecisionTec(
            ResultadoAccionTec.Error, ClavePorCodigo.TryGetValue(error.Codigo, out var clave) ? textos[clave].Value : null);

    /// <summary>
    /// El estado que da <c>ObtenerQuienLeeQuery</c>: el que guarda la base, salvo un Activo o un Suspendido con cierre real, que llega
    /// como Finalizado (<c>ObtenerQuienLeeQueryHandler.EstadoMostrado</c>). Uno desconocido falla en vez de enseñarse en crudo. Pública solo para los tests
    /// (sin InternalsVisibleTo en CaeManager.Web).
    /// </summary>
    public static EstadoContratoTec Traducir(string estado) => Enum.TryParse<EstadoContratoAcceso>(estado, out var valor)
        ? valor switch
        {
            EstadoContratoAcceso.PendienteDeConfirmar => EstadoContratoTec.PendienteDeAceptar,
            EstadoContratoAcceso.Activo => EstadoContratoTec.Activo,
            EstadoContratoAcceso.Suspendido => EstadoContratoTec.Suspendido,
            EstadoContratoAcceso.Finalizado => EstadoContratoTec.Finalizado,
            EstadoContratoAcceso.Cancelado => EstadoContratoTec.Cancelado,
            EstadoContratoAcceso.Rechazado => EstadoContratoTec.Rechazado,
            _ => throw new ArgumentOutOfRangeException(nameof(estado), estado, "Estado de contrato de acceso sin traducir."),
        }
        : throw new ArgumentOutOfRangeException(nameof(estado), estado, "Estado de contrato de acceso desconocido.");
}
