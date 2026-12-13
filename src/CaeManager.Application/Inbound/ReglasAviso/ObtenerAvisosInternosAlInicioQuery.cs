using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ReglasAviso;

public sealed record OpcionesAvisosInternosInbound(bool Habilitados = false)
{
    public const string Clave = "Inbound:AvisosInternos:Habilitados";
}

public sealed record AvisoInternoAlInicioDto(EstadoParaAvisoInbound? Situacion, string Centro, DateOnly Fecha);

public sealed record CentroAvisoAlInicioDto
{
    public required Guid Id { get; init; }
    public required string Nombre { get; init; }
    public required Guid ClienteEmpresarialId { get; init; }
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerAvisosInternosAlInicioQuery : IRequest<IReadOnlyList<AvisoInternoAlInicioDto>>
{
    public const int Limite = 10;
}

public sealed class ObtenerAvisosInternosAlInicioQueryHandler(
    ITenantActual tenantActual, ICurrentUserService usuario, IActorAuditoria auditoria,
    IAutorizacionInbound autorizacionInbound, ISender mediador, IAlcanceDatosService alcanceDatos,
    IReglasAvisoInboundRepository repositorio, TimeProvider reloj, OpcionesAvisosInternosInbound? opciones = null)
    : IRequestHandler<ObtenerAvisosInternosAlInicioQuery, IReadOnlyList<AvisoInternoAlInicioDto>>
{
    public async Task<IReadOnlyList<AvisoInternoAlInicioDto>> Handle(
        ObtenerAvisosInternosAlInicioQuery request, CancellationToken cancellationToken)
    {
        if (opciones?.Habilitados != true || tenantActual.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return [];

        var actor = await auditoria.ObtenerAsync();
        if (actor.Via != TipoViaAcceso.Normal || actor.UsuarioSimuladoId is not null
            || actor.ActorRealUsuarioId is not { } usuarioId || usuarioId == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() != usuarioId
            || await usuario.ObtenerTenantOrigenIdAsync() != tenantId
            || await usuario.ObtenerRolOrigenAsync() != "GestorCae"
            || await usuario.ObtenerRolEfectivoAsync() != "GestorCae"
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || !await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return [];

        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora.UtcDateTime);
        const int limite = ObtenerAvisosInternosAlInicioQuery.Limite;
        // La entrega de sesión puede haberse confirmado aunque el correo siga pendiente.
        var avisos = await repositorio.Avisos
            .Where(a => a.TenantId == tenantId && a.DiaPrevisto <= hoy
                && a.Entregas.Any(e => e.TenantId == tenantId && e.UsuarioId == usuarioId
                    && e.Canal == CanalAvisoInbound.InicioSesion && e.Estado == EstadoEntregaAvisoInbound.Entregado))
            .OrderByDescending(a => a.DiaPrevisto).ThenByDescending(a => a.Id)
            .Select(a => new { a.ReglaId, a.RevisionProgramada, a.HechoId, a.DiaPrevisto, a.GrupoDestinoId, a.ToleranciaHasta })
            .Take(limite).ToListAsync(cancellationToken);
        if (avisos.Count == 0)
            return [];

        var ids = avisos.Select(a => a.ReglaId).Distinct().ToArray();
        // Otra ola de serie puede cortar la repetición aunque no tenga entrega de sesión.
        var aplicables = await repositorio.Reglas.Where(r => r.TenantId == tenantId && r.Activa && !r.Retirada
                && r.ActivaDesde <= hoy && ((r.DeSerie && r.Disparador == DisparadorAvisoInbound.Vencimiento)
                    || (ids.Contains(r.Id) && r.AlIniciarSesion)))
            .Include(r => r.Centros).ToListAsync(cancellationToken);
        var reglas = aplicables.Where(r => ids.Contains(r.Id) && r.AlIniciarSesion).ToList();
        if (reglas.Count == 0)
            return [];

        var clientesEmpresariales = await repositorio.ClientesEmpresarialesDelDestinatarioAsync(
            tenantId, usuarioId, ahora, cancellationToken);
        if (clientesEmpresariales is { Length: 0 })
            return [];

        var vigentes = reglas.ToDictionary(r => (r.Id, r.Revision), r => r.ParaMotor());
        var motor = vigentes.Values.Concat(aplicables.Except(reglas).Select(r => r.ParaMotor())).ToArray();
        var activas = await repositorio.CaducidadesActivasAsync(tenantId, cancellationToken);
        var cartera = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var consulta = repositorio.CentrosConContrato(tenantId, hoy);
        if (clientesEmpresariales is not null)
            consulta = consulta.Where(c => clientesEmpresariales.Contains(c.ClienteEmpresarialId));
        if (cartera is not null)
            consulta = consulta.Where(c => cartera.Contains(c.Id));
        if (!reglas.Any(r => r.TodosLosCentros))
        {
            var seleccion = reglas.SelectMany(r => r.Centros).Select(c => c.CentroId).Distinct().ToArray();
            consulta = consulta.Where(c => seleccion.Contains(c.Id));
        }

        // shortcut: se valoran hasta 20 Centros por inicio, buscar por Centro cuando la entrega conserve su procedencia
        var centros = await consulta.OrderBy(c => c.Nombre).ThenBy(c => c.Id).Take(20).ToListAsync(cancellationToken);
        var hechos = new Dictionary<Guid, List<HechoParaAvisoInbound>>();
        var resultado = new List<(Guid ClienteEmpresarialId, AvisoInternoAlInicioDto Aviso)>();
        foreach (var aviso in avisos)
        {
            if (aviso.RevisionProgramada is not { } revision || !vigentes.TryGetValue((aviso.ReglaId, revision), out var regla))
                continue;

            var clave = new ClaveAvisoInbound(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto);
            foreach (var centro in centros)
            {
                if (!regla.AplicaEl(centro.Id, aviso.DiaPrevisto))
                    continue;

                if (!hechos.TryGetValue(centro.Id, out var candidatos))
                {
                    if (!await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
                        continue;
                    candidatos = await repositorio.HechosDelCentroAsync(tenantId, new(centro.Id, centro.ClienteEmpresarialId),
                        ahora.UtcDateTime, cancellationToken);
                    hechos.Add(centro.Id, candidatos);
                }

                var hecho = AvisosInternosInbound.HechoVigente(hoy, clave, aviso.ToleranciaHasta, motor,
                    candidatos.Where(h => h.CentroId == centro.Id), activas);
                if (hecho is null)
                    continue;

                resultado.Add((centro.ClienteEmpresarialId,
                    new(aviso.HechoId.HasValue ? hecho.Estado : null, centro.Nombre, aviso.DiaPrevisto)));
                if (resultado.Count == limite || aviso.HechoId.HasValue)
                    break;
            }
            if (resultado.Count == limite)
                break;
        }

        if (resultado.Count == 0 || tenantActual.TenantId != tenantId)
            return [];
        var actuales = await repositorio.ClientesEmpresarialesDelDestinatarioAsync(
            tenantId, usuarioId, reloj.GetUtcNow(), cancellationToken);
        if (tenantActual.TenantId != tenantId || DiaDeNegocio.Hoy(reloj) != hoy)
            return [];
        return resultado.Where(r => actuales is null || actuales.Contains(r.ClienteEmpresarialId))
            .Select(r => r.Aviso).ToList();
    }
}
