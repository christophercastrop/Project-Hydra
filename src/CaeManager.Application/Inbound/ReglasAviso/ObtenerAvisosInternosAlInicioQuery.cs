using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Application.Usuarios;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.Requisitos;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ReglasAviso;

public sealed class OpcionesAvisosInternosInbound(Func<string?> leer)
{
    public OpcionesAvisosInternosInbound(bool habilitados = false) : this(() => habilitados.ToString()) { }

    public bool Habilitados => EstaHabilitado(leer());
    public static bool EstaHabilitado(string? valor) => bool.TryParse(valor, out var activo) && activo;
    public const string Clave = "Inbound:AvisosInternos:Habilitados";
}

public sealed record AvisoInternoAlInicioDto(EstadoParaAvisoInbound? Situacion, string Centro,
    DateOnly DiaPrevisto, DateOnly? Vencimiento = null)
{
    public int CentrosAdicionales { get; init; }
}

public sealed record AvisosAlInicioDto(IReadOnlyList<AvisoInternoAlInicioDto> Elementos, int TotalElementos,
    bool LecturaIncompleta = false, bool Error = false)
{
    public static AvisosAlInicioDto Vacio { get; } = new([], 0);
    public bool HayMas => TotalElementos > Elementos.Count;
}

public sealed record CentroAvisoAlInicioDto
{
    public required Guid Id { get; init; }
    public required string Nombre { get; init; }
    public required Guid ClienteEmpresarialId { get; init; }
}

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerAvisosInternosAlInicioQuery : IRequest<AvisosAlInicioDto>
{
    public const int Limite = 10;
}

public sealed class ObtenerAvisosInternosAlInicioQueryHandler(
    ITenantActual tenantActual, ICurrentUserService usuario, IActorAuditoria auditoria,
    IAutorizacionInbound autorizacionInbound, ISender mediador, IAlcanceDatosService alcanceDatos,
    IReglasAvisoInboundRepository repositorio, TimeProvider reloj, OpcionesAvisosInternosInbound? opciones = null)
    : IRequestHandler<ObtenerAvisosInternosAlInicioQuery, AvisosAlInicioDto>
{
    public async Task<AvisosAlInicioDto> Handle(
        ObtenerAvisosInternosAlInicioQuery request, CancellationToken cancellationToken)
    {
        if (opciones?.Habilitados != true
            || !await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken)
            || tenantActual.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return AvisosAlInicioDto.Vacio;

        var actor = await auditoria.ObtenerAsync();
        if (actor.Via != TipoViaAcceso.Normal || actor.UsuarioSimuladoId is not null
            || actor.ActorRealUsuarioId is not { } usuarioId || usuarioId == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() != usuarioId
            || await usuario.ObtenerTenantOrigenIdAsync() != tenantId
            || await usuario.ObtenerRolEfectivoAsync() != AutoridadSobreCuentas.RolGestorCae
            || !await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return AvisosAlInicioDto.Vacio;

        var ahora = reloj.GetUtcNow();
        var hoy = DiaDeNegocio.De(ahora.UtcDateTime);
        const int limite = ObtenerAvisosInternosAlInicioQuery.Limite;
        // Ventana de Inicio, también para los avisos sin repetición que podrían seguir abiertos
        // indefinidamente. Cubre la tolerancia máxima más un intervalo completo de repetición
        // (30 días en PautaAvisoInbound), superior también a los umbrales de 90 días y al resumen semanal.
        var desde = hoy.AddDays(-(AtributosRequisito.ToleranciaMaximaDias + 30));
        // La entrega de sesión puede haberse confirmado aunque el correo siga pendiente.
        var confirmados = await repositorio.Avisos
            .Where(a => a.TenantId == tenantId && a.DiaPrevisto >= desde && a.DiaPrevisto <= hoy
                && a.Entregas.Any(e => e.TenantId == tenantId && e.UsuarioId == usuarioId
                    && e.Canal == CanalAvisoInbound.InicioSesion && e.Estado == EstadoEntregaAvisoInbound.Entregado))
            .Select(a => new
            {
                a.ReglaId,
                a.HechoId,
                a.DiaPrevisto,
                a.GrupoDestinoId,
                a.ToleranciaHasta,
                a.PautaProgramada,
                a.CentrosOrigen
            })
            .ToListAsync(cancellationToken);
        var ids = confirmados.Select(a => a.ReglaId).Distinct().ToArray();
        if (ids.Length == 0)
            return AvisosAlInicioDto.Vacio;

        // Otra ola de serie puede cortar la repetición aunque no tenga entrega de sesión.
        var aplicables = await repositorio.Reglas.Where(r => r.TenantId == tenantId && r.Activa && !r.Retirada
                && r.ActivaDesde <= hoy && ((r.DeSerie && r.Disparador == DisparadorAvisoInbound.Vencimiento)
                    || ids.Contains(r.Id)))
            .Include(r => r.Centros).ToListAsync(cancellationToken);
        var reglas = aplicables.Where(r => ids.Contains(r.Id)).ToList();
        if (reglas.Count == 0)
            return AvisosAlInicioDto.Vacio;

        var clientesEmpresariales = await repositorio.ClientesEmpresarialesDelDestinatarioAsync(
            tenantId, usuarioId, ahora, cancellationToken);
        if (clientesEmpresariales is { Length: 0 })
            return AvisosAlInicioDto.Vacio;

        var vigentes = reglas.ToDictionary(r => r.Id, r => r.ParaMotor());
        var olas = aplicables.Where(r => r.DeSerie && r.Disparador == DisparadorAvisoInbound.Vencimiento)
            .Select(r => r.ParaMotor()).ToArray();
        var activas = await repositorio.CaducidadesActivasAsync(tenantId, cancellationToken);
        var candidatos = new List<(ClaveAvisoInbound Clave, DateOnly? ToleranciaHasta, ReglaAvisoInbound Regla,
            HashSet<Guid>? Origenes, ReglaAvisoInbound[] Motor)>();
        foreach (var aviso in confirmados)
        {
            if (!vigentes.TryGetValue(aviso.ReglaId, out var actual))
                continue;
            var regla = aviso.PautaProgramada is { } pauta
                ? actual.ParaEntregaConfirmada(pauta, aviso.DiaPrevisto, aviso.CentrosOrigen) : actual;
            if (PuedeSeguirVigente(regla.Pauta, hoy.DayNumber - aviso.DiaPrevisto.DayNumber, activas))
                candidatos.Add((new(aviso.GrupoDestinoId, aviso.ReglaId, aviso.HechoId, aviso.DiaPrevisto),
                    aviso.ToleranciaHasta, regla, aviso.CentrosOrigen?.ToHashSet(),
                    [regla, .. olas.Where(r => r.Id != regla.Id)]));
        }
        if (candidatos.Count == 0)
            return AvisosAlInicioDto.Vacio;

        var cartera = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var consulta = repositorio.CentrosConContrato(tenantId, hoy);
        if (clientesEmpresariales is not null)
            consulta = consulta.Where(c => clientesEmpresariales.Contains(c.ClienteEmpresarialId));
        if (cartera is not null)
            consulta = consulta.Where(c => cartera.Contains(c.Id));
        if (!candidatos.Any(c => c.Regla.TodosLosCentros))
        {
            // La procedencia de la entrega acota la búsqueda. La autoridad es siempre la cartera actual.
            var sinOrigen = candidatos.Where(c => c.Origenes is null).Select(c => c.Regla.Id).ToHashSet();
            var seleccion = reglas.Where(r => sinOrigen.Contains(r.Id)).SelectMany(r => r.Centros).Select(c => c.CentroId)
                .Concat(candidatos.SelectMany(c => c.Origenes ?? [])).Distinct().ToArray();
            consulta = consulta.Where(c => seleccion.Contains(c.Id));
        }
        // El nombre ordena los Centros del resumen. La gravedad solo se conoce tras revalidar todo el lote.
        var centros = await consulta.OrderBy(c => c.Nombre).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var indices = Enumerable.Range(0, candidatos.Count);
        var sinProcedencia = indices.Where(i => candidatos[i].Origenes is null).ToArray();
        var porOrigen = indices.SelectMany(i => candidatos[i].Origenes ?? [], (i, id) => (i, id))
            .ToLookup(x => x.id, x => x.i);
        var autorizados = new List<CentroAvisoAlInicioDto>();
        // Las entregas antiguas sin procedencia pueden aplicar a todos los Centros. No materializar ese producto.
        IEnumerable<int> Aplicables(Guid centroId) => porOrigen[centroId].Concat(sinProcedencia)
            .Where(i => candidatos[i].Regla.AplicaEl(centroId, candidatos[i].Clave.DiaPrevisto));

        var fallidos = 0;
        foreach (var centro in centros)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Aplicables(centro.Id).Any())
                continue;

            try
            {
                if (await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
                    autorizados.Add(centro);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                fallidos++;
            }
        }

        Dictionary<Guid, List<HechoParaAvisoInbound>> lote = [];
        if (autorizados.Count > 0)
        {
            try
            {
                lote = await repositorio.HechosDeCentrosAsync(tenantId,
                    autorizados.Select(c => new CentroDeAvisosInbound(c.Id, c.ClienteEmpresarialId)).ToArray(),
                    ahora.UtcDateTime, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Sin la lectura común, ningún Centro del lote tiene hechos acreditados.
                lote = [];
            }
        }

        var resultado = new List<(Guid ClienteEmpresarialId, ClaveAvisoInbound Clave, AvisoInternoAlInicioDto Aviso)>();
        var resueltos = new HashSet<int>();
        var leidos = 0;
        foreach (var centro in autorizados)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (resueltos.Count == candidatos.Count)
                break;
            var aplican = Aplicables(centro.Id).Where(i => !resueltos.Contains(i)).Order().ToArray();
            if (aplican.Length == 0)
                continue;
            if (!lote.TryGetValue(centro.Id, out var hechos))
            {
                fallidos++;
                continue;
            }
            leidos++;
            var porId = hechos.Where(h => h.CentroId == centro.Id).ToLookup(h => h.HechoId);
            foreach (var indice in aplican)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidato = candidatos[indice];
                var clave = candidato.Clave;
                var hecho = AvisosInternosInbound.HechoVigente(hoy, clave, candidato.ToleranciaHasta, candidato.Motor,
                    clave.HechoId is { } id ? porId[id] : hechos.Where(h => h.CentroId == centro.Id), activas);
                if (hecho is null)
                    continue;

                var individual = clave.HechoId.HasValue;
                resultado.Add((centro.ClienteEmpresarialId, clave, new(individual ? hecho.Estado : null,
                    centro.Nombre, clave.DiaPrevisto, individual ? hecho.Vencimiento : null)));
                if (individual)
                    resueltos.Add(indice);
            }
        }

        if (tenantActual.TenantId != tenantId)
            return AvisosAlInicioDto.Vacio;
        var actuales = await repositorio.ClientesEmpresarialesDelDestinatarioAsync(
            tenantId, usuarioId, reloj.GetUtcNow(), cancellationToken);
        if (tenantActual.TenantId != tenantId || DiaDeNegocio.Hoy(reloj) != hoy || actuales is { Length: 0 })
            return AvisosAlInicioDto.Vacio;
        const int maximoNombres = 3;
        var filas = resultado.Where(r => actuales is null || actuales.Contains(r.ClienteEmpresarialId))
            .GroupBy(r => r.Clave)
            .Select(g => g.First().Aviso with
            {
                Centro = string.Join(", ", g.Take(maximoNombres).Select(r => r.Aviso.Centro)),
                CentrosAdicionales = Math.Max(0, g.Count() - maximoNombres),
            })
            .OrderBy(f => Gravedad(f.Situacion)).ThenBy(f => f.Vencimiento ?? f.DiaPrevisto).ThenBy(f => f.Centro)
            .ToList();
        return new(filas.Take(limite).ToList(), filas.Count,
            LecturaIncompleta: fallidos > 0 && leidos > 0, Error: fallidos > 0 && leidos == 0);
    }

    // El motor solo conserva la última repetición. El umbral cero, en cambio, puede
    // seguir acreditando el vencimiento durante la tolerancia y después de ella.
    private static bool PuedeSeguirVigente(PautaAvisoInbound pauta, int dias, bool caducidadesActivas)
    {
        if (pauta.Disparador == DisparadorAvisoInbound.ResumenPeriodico)
            return dias < 7;
        if (pauta.Disparador == DisparadorAvisoInbound.Vencimiento)
        {
            if (!caducidadesActivas)
                return false;
            if (pauta.DiasUmbral == 0)
                return true;
            if (dias >= pauta.DiasUmbral)
                return false;
        }
        return pauta.RepetirCadaDias == 0 || dias < pauta.RepetirCadaDias;
    }

    private static int Gravedad(EstadoParaAvisoInbound? estado) => estado switch
    {
        EstadoParaAvisoInbound.Vencido => 0,
        EstadoParaAvisoInbound.EnTolerancia => 1,
        EstadoParaAvisoInbound.Rechazado or EstadoParaAvisoInbound.Incompleto => 2,
        EstadoParaAvisoInbound.Vigente => 3,
        null => 5,
        _ => 4,
    };
}
