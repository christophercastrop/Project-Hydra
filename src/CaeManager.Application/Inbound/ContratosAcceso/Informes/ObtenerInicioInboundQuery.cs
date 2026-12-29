using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ContratosAcceso.Informes;

/// <summary>IN-35. Lectura interactiva. La cola deja la misma traza en el Tenant propietario que abrir su listado.</summary>
/// <param name="Parte">
/// Cada parte es una lectura aparte, con las mismas comprobaciones: contar los documentos lee la cola entera, y lo demás no espera.
/// </param>
[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerInicioInboundQuery(ParteInicioInbound Parte) : IRequest<InicioInboundDto?>;

public enum ParteInicioInbound
{
    Reclamaciones,
    DocumentosPorValidar,
}

/// <summary>
/// Los valores nulos significan que el contador no está disponible o que no es el de la parte pedida. Cada contador de más se paga
/// en cada visita. <paramref name="HayContratosAlAlcance"/> viene con la parte de reclamaciones: si hay algún contrato de acceso
/// entre los que el listado enseñaría a quien mira.
/// </summary>
public sealed record InicioInboundDto(DateOnly Dia, int? DocumentosPorValidar, ReclamacionesInicioInboundDto? Reclamaciones,
    bool? HayContratosAlAlcance = null);

public sealed record ReclamacionesInicioInboundDto(int EmpresasConPendientes, int EmpresasConAvisos,
    int EmpresasDistintas, int ParticipacionesSinValorar);

public sealed class DisponibilidadColaInicioInbound(Func<string?> leer)
{
    public const string Clave = "Inbound:Validacion:Habilitado";
    public bool Habilitada => bool.TryParse(leer(), out var activa) && activa;
}

public sealed class ObtenerInicioInboundQueryHandler(
    IAutorizacionInbound autorizacion, IAlcanceDatosService alcance, IContratosAccesoQueryContext contratos,
    ISender mediador, ITenantActual tenant, ICurrentUserService usuario, IInvalidadorAlcance invalidador,
    DisponibilidadColaInicioInbound disponibilidad) : IRequestHandler<ObtenerInicioInboundQuery, InicioInboundDto?>
{
    public async Task<InicioInboundDto?> Handle(ObtenerInicioInboundQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } id || id == Guid.Empty
            || contratos.HayTransaccionAbierta)
            return null;

        invalidador.Invalidar();
        if (!await alcance.OperaDesdeElLadoDeGestionAsync(ct) || !await mediador.Send(new LineaInboundVigenteQuery(), ct))
            return null;

        var dia = DiaDeNegocio.Hoy();
        var clientesEmpresariales = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))?.ToHashSet();
        var centrosVisibles = (await alcance.ObtenerCentroIdsVisiblesAsync(ct))?.ToHashSet();
        var validar = await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct);
        int? documentos = null;
        ReclamacionesInicioInboundDto? reclamaciones = null;
        bool? hayContratos = null;
        if (validar && request.Parte == ParteInicioInbound.DocumentosPorValidar && disponibilidad.Habilitada)
        {
            // Que la cola cambie mientras se cuenta no es un fallo: el Inicio dice que no tiene la cifra, sin alerta de error.
            try
            {
                documentos = (await mediador.Send(new ObtenerColaValidacionInboundQuery { SinAntecedentesNiLotes = true }, ct)).Count;
            }
            catch (ColaValidacionCambianteException) { }
        }

        if (validar && request.Parte == ParteInicioInbound.Reclamaciones)
        {
            var listado = await mediador.Send(new ObtenerReclamacionRequisitosInboundQuery(
                Modo: ModoAvisosVencimientoInbound.Proximos30Dias), ct);
            if (listado is null)
                return null;
            var alAlcance = contratos.ContratosAcceso.AsNoTracking();
            if (clientesEmpresariales is not null)
            {
                var ids = clientesEmpresariales.ToList();
                alAlcance = alAlcance.Where(c => ids.Contains(c.ClienteEmpresarialId));
            }
            hayContratos = await alAlcance.AnyAsync(ct);
            var pendientes = listado.EmpresasContratistas.Where(e => e.Pendientes.Count > 0)
                .Select(e => e.EmpresaContratistaId)
                .Concat(listado.ComprobacionesPorReclamar.Select(c => c.EmpresaContratistaId)).ToHashSet();
            var avisos = listado.EmpresasContratistas.Where(e => e.Avisos.Count > 0)
                .Select(e => e.EmpresaContratistaId).ToHashSet();
            reclamaciones = new(pendientes.Count, avisos.Count, pendientes.Union(avisos).Count(), listado.ParticipacionesSinValorar);
        }

        // La cola usa una lectura entre Tenants con traza propia. No envolver las consultas en
        // una transacción común ni publicar un resumen que mezcle sesiones o días de negocio.
        invalidador.Invalidar();
        if (tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != id
            || !await alcance.OperaDesdeElLadoDeGestionAsync(ct)
            || !MismaCartera(clientesEmpresariales, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !MismaCartera(centrosVisibles, await alcance.ObtenerCentroIdsVisiblesAsync(ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || validar != await autorizacion.TieneAsync(CapacidadInbound.ValidarInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.Hoy() != dia)
            return null;

        return new(dia, disponibilidad.Habilitada ? documentos : null, reclamaciones, hayContratos);
    }

    internal static bool MismaCartera(HashSet<Guid>? inicial, IReadOnlyList<Guid>? actual) =>
        inicial is null ? actual is null : actual is not null && inicial.SetEquals(actual);
}
