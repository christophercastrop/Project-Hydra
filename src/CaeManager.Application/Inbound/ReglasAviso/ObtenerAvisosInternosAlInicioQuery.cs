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
        if (opciones?.Habilitados != true
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return [];

        var actor = await auditoria.ObtenerAsync();
        if (actor.Via != TipoViaAcceso.Normal || actor.UsuarioSimuladoId is not null
            || actor.ActorRealUsuarioId is not { } usuarioId || usuarioId == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() != usuarioId
            || await usuario.ObtenerTenantOrigenIdAsync() != tenantId
            || await usuario.ObtenerRolOrigenAsync() != "GestorCae"
            || await usuario.ObtenerRolEfectivoAsync() != "GestorCae"
            || !await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return [];

        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora.UtcDateTime);
        const int limite = ObtenerAvisosInternosAlInicioQuery.Limite;
        // La entrega de sesión puede haberse confirmado aunque el correo siga pendiente.
        var confirmados = repositorio.Avisos
            .Where(a => a.TenantId == tenantId && a.DiaPrevisto <= hoy
                && a.Entregas.Any(e => e.TenantId == tenantId && e.UsuarioId == usuarioId
                    && e.Canal == CanalAvisoInbound.InicioSesion && e.Estado == EstadoEntregaAvisoInbound.Entregado))
            .Select(a => new { a.Id, a.ReglaId, a.RevisionProgramada, a.HechoId, a.DiaPrevisto, a.GrupoDestinoId, a.ToleranciaHasta });
        var ids = await confirmados.Select(a => a.ReglaId).Distinct().ToArrayAsync(cancellationToken);
        if (ids.Length == 0)
            return [];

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

        var centros = await consulta.OrderBy(c => c.Nombre).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var hechos = new Dictionary<Guid, List<HechoParaAvisoInbound>>();
        var resultado = new List<(Guid ClienteEmpresarialId, AvisoInternoAlInicioDto Aviso)>();
        // El límite es de filas vigentes. Las entregas ya resueltas no ocupan una plaza.
        var idsVigentes = reglas.Select(r => r.Id).ToArray();
        var ordenados = confirmados.Where(a => idsVigentes.Contains(a.ReglaId))
            .OrderByDescending(a => a.DiaPrevisto).ThenByDescending(a => a.Id);
        for (var salto = 0; resultado.Count < limite; salto += limite)
        {
            var pagina = await ordenados.Skip(salto).Take(limite).ToListAsync(cancellationToken);
            foreach (var aviso in pagina)
            {
                if (aviso.RevisionProgramada is { } revision && vigentes.TryGetValue((aviso.ReglaId, revision), out var regla))
                    await AgregarAsync(new(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto), aviso.ToleranciaHasta, regla);
                if (resultado.Count == limite)
                    break;
            }
            if (pagina.Count < limite)
                break;
        }

        async Task AgregarAsync(ClaveAvisoInbound clave, DateOnly? toleranciaHasta, ReglaAvisoInbound regla)
        {
            foreach (var centro in centros)
            {
                if (!regla.AplicaEl(centro.Id, clave.DiaPrevisto))
                    continue;

                if (!hechos.TryGetValue(centro.Id, out var candidatos))
                {
                    if (!await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
                        continue;
                    candidatos = await repositorio.HechosDelCentroAsync(tenantId, new(centro.Id, centro.ClienteEmpresarialId),
                        ahora.UtcDateTime, cancellationToken);
                    hechos.Add(centro.Id, candidatos);
                }

                var hecho = AvisosInternosInbound.HechoVigente(hoy, clave, toleranciaHasta, motor,
                    candidatos.Where(h => h.CentroId == centro.Id), activas);
                if (hecho is null)
                    continue;

                resultado.Add((centro.ClienteEmpresarialId,
                    new(clave.HechoId.HasValue ? hecho.Estado : null, centro.Nombre, clave.DiaPrevisto)));
                if (resultado.Count == limite || clave.HechoId.HasValue)
                    break;
            }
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
