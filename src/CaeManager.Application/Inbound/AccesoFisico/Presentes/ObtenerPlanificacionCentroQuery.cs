using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.AccesoFisico.Presentes;

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerPlanificacionCentroQuery(Guid CentroId, DateOnly Dia) : IRequest<PlanificacionCentroDto?>
{
    public CursorAvisosCentro? DespuesDe { get; init; }
    public SimulacionRecorridoCentro? Recorrido { get; init; }
}

/// <summary>
/// Sitúa la siguiente página de avisos. Con cursor, una respuesta nula también significa que el plan ha cambiado desde la
/// página anterior: quien pagine vuelve a pedir sin cursor antes de concluir que el Centro no existe o no se ve.
/// </summary>
public sealed record CursorAvisosCentro(DateOnly Dia, Guid RevisionMatrizId, Guid Primero, Guid PrimeraVersion,
    Guid Segundo, Guid SegundaVersion, string Trabajos);

public sealed record ZonaPlanificadaDto(Guid Id, Guid Version, string Nombre, DateTime? RetiradaEnUtc);
public sealed record TrabajoPrevistoDto(Guid Id, Guid Version, Guid ContratoAccesoId, Guid EmpresaContratistaId,
    Guid ParticipacionId, Guid ActividadContratoId, Guid ActividadId, Guid ZonaId, DateTime DesdeUtc,
    DateTime HastaUtc, bool RequiereRevision);
public sealed record MedidaAcordadaDto(Guid Id, string Medida, DateTime AcordadaEnUtc);
public sealed record AvisoPlanificadoDto(Guid PrimerTrabajoId, Guid SegundoTrabajoId, DateTime DesdeUtc,
    DateTime HastaUtc, DateTime InicioCompletoUtc, DateTime FinCompletoUtc, MedidaAcordadaDto? MedidaAcordada);
public sealed record PlanificacionCentroDto(IReadOnlyList<ZonaPlanificadaDto> Zonas, IReadOnlyList<TrabajoPrevistoDto> Trabajos,
    Guid? RevisionMatrizId, IReadOnlyList<AvisoPlanificadoDto> Coincidencias, CursorAvisosCentro? Siguiente)
{
    public IReadOnlyList<RevisionDeTramoDto>? RevisionRecorrido { get; init; }
}

public sealed record SolicitudConTrabajo(SolicitudPermisoTrabajoCentro Solicitud, TrabajoProgramadoCentro Trabajo);

public interface ILectorPlanificacionCentro : ILectorReglasDocumentalesPermiso
{
    Task<List<SolicitudConTrabajo>> SolicitudesAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct);
    Task<bool> CubreFranjaAsync(Guid centro, Guid trabajo, Guid version, DateTime desde, DateTime hasta, CancellationToken ct);
    Task<List<MedidaConcurrenciaCentro>> MedidasAsync(Guid centro, Guid matriz, Guid[] versiones, CancellationToken ct);
    Task<List<ZonaTrabajoCentro>> ZonasAsync(Guid centro, Guid[] utilizadas, CancellationToken ct);
    Task<List<TrabajoProgramadoCentro>> TrabajosAsync(Guid centro, DateTime desde, DateTime hasta, CancellationToken ct);
}

public sealed class ObtenerPlanificacionCentroQueryHandler(ILectorPlanificacionCentro plan,
    IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance, IAutorizacionInbound autorizacion,
    ISender mediador, IInvalidadorAlcance invalidador, ITenantActual tenant, ICurrentUserService usuario, TimeProvider reloj,
    ILectorMatrizConcurrencia matrices, ILectorSucesosCentro sucesos)
    : IRequestHandler<ObtenerPlanificacionCentroQuery, PlanificacionCentroDto?>
{
    public async Task<PlanificacionCentroDto?> Handle(ObtenerPlanificacionCentroQuery request, CancellationToken ct)
    {
        if (!await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || request.CentroId == Guid.Empty || contratos.HayTransaccionAbierta
            || tenant.TenantId is not { } propietario || propietario == Guid.Empty
            || await usuario.ObtenerUsuarioActualIdAsync() is not { } actor || actor == Guid.Empty
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct)
            || request.Dia == DateOnly.MinValue || request.Dia == DateOnly.MaxValue)
            return null;

        var centro = request.CentroId;
        var dia = DiaDeNegocio.De(reloj.GetUtcNow());
        HashSet<Guid>? cartera = null;
        Guid? clienteEmpresarial = null;
        var resultado = await contratos.EnInstantaneaDeLecturaAsync<PlanificacionCentroDto?>(async dentro =>
        {
            invalidador.Invalidar();
            if (!await Visible(centro, dentro))
                return null;
            cartera = (await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, dentro))?.ToHashSet();
            clienteEmpresarial = await matrices.ClienteEmpresarialAsync(centro, dentro);
            if (clienteEmpresarial is not { } empresa || cartera is not null && !cartera.Contains(empresa))
                return null;
            var guardada = await matrices.ActualAsync(centro, dentro);
            if (guardada is not null && (guardada.TenantId != propietario || guardada.CentroId != centro))
                return null;
            var inicio = DiaDeNegocio.InicioEnUtc(request.Dia);
            var fin = DiaDeNegocio.InicioEnUtc(request.Dia.AddDays(1));
            var (zonas, previstos, franjas) = await CargarAsync(plan, contratos, alcance, centro, empresa, inicio, fin, dentro);
            IReadOnlyList<RevisionDeTramoDto>? recorrido = null;
            if (request.Recorrido is { } simulacion)
            {
                if (request.Dia < dia || request.DespuesDe is not null)
                    return null;
                var paralizadas = await sucesos.ParalizadasAsync(centro, dentro);
                recorrido = RevisarRecorridoCentro.Simular(simulacion, inicio, fin, zonas, previstos,
                    franjas, guardada?.Pares(), paralizadas.ToHashSet(), dentro);
                if (recorrido is null)
                    return null;
            }

            const int maximo = 200;
            var versiones = previstos.ToDictionary(t => t.Id, t => t.Version);
            var porTrabajo = previstos.ToDictionary(t => t.Id);
            var cursor = request.DespuesDe;
            // El orden de los avisos sale de todos los trabajos vigentes del día: si entra, sale o cambia uno, el cursor
            // saltaría avisos en silencio.
            var huella = Huella(franjas, versiones);
            if (cursor is not null && (cursor.Dia != request.Dia || cursor.RevisionMatrizId != guardada?.Id
                || cursor.Trabajos != huella
                || !versiones.TryGetValue(cursor.Primero, out var v1) || cursor.PrimeraVersion != v1
                || !versiones.TryGetValue(cursor.Segundo, out var v2) || cursor.SegundaVersion != v2))
                return null;
            var pagina = new List<AvisoPlanificadoDto>();
            CursorAvisosCentro? siguiente = null;
            foreach (var c in ConcurrenciaActividades.Detectar(franjas, guardada?.Pares() ?? [], dentro))
            {
                var a = c.Primera.TrabajoProgramadoId!.Value;
                var b = c.Segunda.TrabajoProgramadoId!.Value;
                if (a.CompareTo(b) > 0)
                    (a, b) = (b, a);
                if (cursor is not null)
                {
                    if (cursor.Primero == a && cursor.Segundo == b)
                        cursor = null;
                    continue;
                }
                if (pagina.Count == maximo)
                {
                    var ultimo = pagina[^1];
                    siguiente = new(request.Dia, guardada!.Id, ultimo.PrimerTrabajoId, versiones[ultimo.PrimerTrabajoId],
                        ultimo.SegundoTrabajoId, versiones[ultimo.SegundoTrabajoId], huella);
                    break;
                }
                var primero = porTrabajo[a];
                var segundo = porTrabajo[b];
                pagina.Add(new(a, b, c.DesdeUtc, c.HastaUtc!.Value,
                    primero.DesdeUtc > segundo.DesdeUtc ? primero.DesdeUtc : segundo.DesdeUtc,
                    primero.HastaUtc < segundo.HastaUtc ? primero.HastaUtc : segundo.HastaUtc, null));
            }
            if (cursor is not null)
                return null;
            var cruces = pagina.ToArray();
            if (guardada is not null && cruces.Length > 0)
            {
                var incluidas = cruces.SelectMany(c => new[] { versiones[c.PrimerTrabajoId], versiones[c.SegundoTrabajoId] })
                    .Distinct().ToArray();
                var medidas = (await plan.MedidasAsync(centro, guardada.Id, incluidas, dentro))
                    .ToDictionary(m => (m.PrimerTrabajoId, m.SegundoTrabajoId, m.PrimeraVersion, m.SegundaVersion));
                for (var i = 0; i < cruces.Length; i++)
                {
                    var c = cruces[i];
                    var clave = (c.PrimerTrabajoId, c.SegundoTrabajoId, versiones[c.PrimerTrabajoId], versiones[c.SegundoTrabajoId]);
                    if (medidas.TryGetValue(clave, out var medida))
                        cruces[i] = c with { MedidaAcordada = new(medida.Id, medida.Medida, medida.AcordadaEnUtc) };
                }
            }
            return new PlanificacionCentroDto(zonas.Select(z => new ZonaPlanificadaDto(z.Id, z.Version, z.Nombre, z.RetiradaEnUtc)).ToArray(),
                previstos, guardada?.Id, cruces, siguiente)
            { RevisionRecorrido = recorrido };
        }, ct);

        invalidador.Invalidar();
        if (resultado is null || tenant.TenantId != propietario || await usuario.ObtenerUsuarioActualIdAsync() != actor
            || !await Visible(centro, ct)
            || await matrices.ClienteEmpresarialAsync(centro, ct) != clienteEmpresarial
            || !ObtenerInicioInboundQueryHandler.MismaCartera(cartera, await ContratoAccesoAutorizacion.CarteraDeClientesEmpresarialesAsync(alcance, ct))
            || !await autorizacion.TieneAsync(CapacidadInbound.GestionarInbound, ct)
            || !await autorizacion.TieneAsync(CapacidadInbound.LeerInbound, ct)
            || !await mediador.Send(new LineaInboundVigenteQuery(), ct) || DiaDeNegocio.De(reloj.GetUtcNow()) != dia)
            return null;
        return resultado;
    }

    internal static async Task<(List<ZonaTrabajoCentro> Zonas, List<TrabajoPrevistoDto> Trabajos, List<FranjaActividad> Franjas)>
        CargarAsync(ILectorPlanificacionCentro plan, IContratosAccesoQueryContext contratos, IAlcanceDatosService alcance,
            Guid centro, Guid empresa, DateTime inicio, DateTime fin, CancellationToken dentro)
    {
        var trabajos = await plan.TrabajosAsync(centro, inicio, fin, dentro);
        var ids = trabajos.Select(t => t.ContratoAccesoId).Distinct().ToArray();
        var visibles = await ContratoAccesoAutorizacion.VisiblesAsync(contratos.ContratosAcceso.Where(c =>
            ids.Contains(c.Id) && c.CentroId == centro && c.ClienteEmpresarialId == empresa && !c.EstaEliminado), alcance, dentro);
        var porContrato = await visibles.AsNoTracking().Include(c => c.Participaciones).ToDictionaryAsync(c => c.Id, dentro);
        var utilizadas = trabajos.Where(t => porContrato.ContainsKey(t.ContratoAccesoId)).Select(t => t.ZonaId).Distinct().ToArray();
        var zonas = await plan.ZonasAsync(centro, utilizadas, dentro);
        var porZona = zonas.ToDictionary(z => z.Id);
        var actividades = await contratos.ActividadesContrato.AsNoTracking()
            .Where(a => ids.Contains(a.ContratoAccesoId)).ToDictionaryAsync(a => a.Id, dentro);
        var previstos = new List<TrabajoPrevistoDto>();
        var franjas = new List<FranjaActividad>();
        foreach (var t in trabajos)
        {
            dentro.ThrowIfCancellationRequested();
            if (!porContrato.TryGetValue(t.ContratoAccesoId, out var contrato))
                continue;
            var vigente = porZona.TryGetValue(t.ZonaId, out var zona)
                && actividades.TryGetValue(t.ActividadContratoId, out var actividad)
                && contrato.Participaciones.SingleOrDefault(p => p.Id == t.ParticipacionContratoAccesoId) is { } participacion
                && t.SigueVigente(contrato, participacion, actividad, zona);
            previstos.Add(new(t.Id, t.Version, t.ContratoAccesoId, t.EmpresaContratistaId, t.ParticipacionContratoAccesoId,
                t.ActividadContratoId, t.ActividadId, t.ZonaId, t.DesdeUtc, t.HastaUtc, !vigente));
            if (vigente)
                franjas.Add(new(centro, t.ZonaId, t.ContratoAccesoId, t.EmpresaContratistaId, t.ActividadId,
                    t.DesdeUtc < inicio ? inicio : t.DesdeUtc, t.HastaUtc > fin ? fin : t.HastaUtc)
                { TrabajoProgramadoId = t.Id });
        }
        return (zonas, previstos, franjas);
    }

    private static string Huella(IEnumerable<FranjaActividad> franjas, IReadOnlyDictionary<Guid, Guid> versiones) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', franjas
            .OrderBy(f => f.TrabajoProgramadoId)
            .Select(f => FormattableString.Invariant(
                $"{f.TrabajoProgramadoId}|{versiones[f.TrabajoProgramadoId!.Value]}|{f.ContratoAccesoId}|{f.EmpresaContratistaId}|{f.ActividadId}|{f.ZonaId}|{f.DesdeUtc.Ticks}|{f.HastaUtc?.Ticks}"))))));

    private async Task<bool> Visible(Guid centro, CancellationToken ct) =>
        await alcance.OperaDesdeElLadoDeGestionAsync(ct) && await alcance.CentroVisibleAsync(centro, ct)
        && await contratos.CentrosVigentes.AnyAsync(c => c == centro, ct);
}
