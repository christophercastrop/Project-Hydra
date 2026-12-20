using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Tenants.Encargo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Inbound.ReglasAviso;

public sealed record CentroReglaAvisoDto
{
    public required Guid Id { get; init; }
    public required string Nombre { get; init; }
    public string? CodigoCentro { get; init; }
    public string? Direccion { get; init; }
}

public sealed record CursorAvisos(DateTime FechaUtc, Guid Id);

public sealed record CambioReglaAvisoDto
{
    public required Guid Id { get; init; }
    public required Guid ReglaId { get; init; }
    public required DateTime FechaUtc { get; init; }
    public required AccionReglaAviso Accion { get; init; }
    public string? NombreRetirada { get; init; }
}

public interface IReglasAvisoInboundRepository
{
    IQueryable<CentroReglaAvisoDto> Centros { get; }
    IQueryable<ReglaAvisoTenantInbound> Reglas { get; }
    IQueryable<AvisoProgramadoInbound> Avisos { get; }
    IQueryable<CentroAvisoAlInicioDto> CentrosConContrato(Guid tenantId, DateOnly hoy);
    Task<Guid[]?> ClientesEmpresarialesDelDestinatarioAsync(
        Guid tenantId, Guid usuarioId, DateTimeOffset ahora, CancellationToken cancellationToken);
    Task<bool> CaducidadesDelTenantActualAsync(CancellationToken cancellationToken);
    Task<bool> CaducidadesActivasAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<Dictionary<Guid, List<HechoParaAvisoInbound>>> HechosDeCentrosAsync(
        Guid tenantId, IReadOnlyList<CentroDeAvisosInbound> centros, DateTime ahoraUtc, CancellationToken cancellationToken);
    IQueryable<CambioReglaAvisoDto> Cambios { get; }
    Task<ReglaAvisoTenantInbound?> ObtenerParaEditarAsync(Guid id, CancellationToken cancellationToken);
    void Agregar(ReglaAvisoTenantInbound regla);
}

// Una regla de serie sin personalizar se identifica por su nombre fijo y versión cero.
// Solo el primer cambio la materializa. En adelante se exige su Id y su revisión.
public sealed record ReferenciaReglaAviso(Guid? Id, string? SerieInicial, int Revision);

public sealed record AjustesReglaAviso(
    string Nombre, bool DeSerie, DisparadorAvisoInbound Disparador, int DiasUmbral, int RepetirCadaDias,
    IReadOnlyList<EstadoParaAvisoInbound> Estados, DayOfWeek? DiaResumen, bool ParaEmpresa,
    bool PorCorreo, bool AlIniciarSesion, bool TodosLosCentros, IReadOnlyList<Guid> Centros, string Asunto, string Cuerpo);

public sealed record ReglaAvisoDto(ReferenciaReglaAviso Referencia, AjustesReglaAviso Ajustes, bool Activa, bool SoloLectura);

public sealed record ReglasAvisoDto(
    IReadOnlyList<ReglaAvisoDto> Reglas, IReadOnlyList<CentroReglaAvisoDto> Centros,
    IReadOnlyList<CambioReglaAvisoDto> Historial, CursorAvisos? Siguiente, bool PuedeElegirTodos, bool DocumentoCaducadoActivo = false);

[AreaDelEncargo("ContratosAcceso")]
public sealed record ObtenerReglasAvisoInboundQuery(CursorAvisos? AntesDe = null) : IRequest<Result<ReglasAvisoDto>>
{
    public const int TamanoPagina = 20;
}

internal sealed class CarteraReglasAviso(IReadOnlyList<CentroReglaAvisoDto> centros, HashSet<Guid> ocultos)
{
    public IReadOnlyList<CentroReglaAvisoDto> Centros { get; } = centros;
    public HashSet<Guid> Ids { get; } = centros.Select(c => c.Id).ToHashSet();

    public bool VeTodos => ocultos.Count == 0;

    public bool Incluye(ReglaAvisoTenantInbound regla) =>
        VeTodos || regla.TodosLosCentros || regla.Centros.Any(c => Ids.Contains(c.CentroId));

    // Solo se evalúa para reglas consultables. Un vínculo de baja no pertenece a ninguno de los dos conjuntos.
    public bool SoloLectura(ReglaAvisoTenantInbound regla) =>
        !VeTodos && (regla.TodosLosCentros || regla.Centros.Any(c => ocultos.Contains(c.CentroId)));

    public static async Task<CarteraReglasAviso?> ObtenerAsync(
        IAlcanceDatosService alcanceDatos, IReglasAvisoInboundRepository repositorio, CancellationToken cancellationToken)
    {
        var ids = await alcanceDatos.ObtenerCentroIdsParaGestionAsync(cancellationToken);
        var consulta = repositorio.Centros;
        if (ids is not null)
            consulta = consulta.Where(c => ids.Contains(c.Id));

        // El selector y la escritura aplican el mismo corte de gestión que Información del Centro.
        var candidatos = await consulta.OrderBy(c => c.Nombre).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var centros = new List<CentroReglaAvisoDto>(candidatos.Count);
        foreach (var centro in candidatos)
        {
            if (await alcanceDatos.CentroParaGestionVisibleAsync(centro.Id, cancellationToken))
                centros.Add(centro);
        }
        if (centros.Count == 0 && (ids is not null || candidatos.Count > 0))
            return null;

        // El catálogo excluye las bajas. De los Centros ajenos a la cartera solo se necesitan los identificadores.
        var visibles = centros.Select(c => c.Id).ToArray();
        var ocultos = await repositorio.Centros.Where(c => !visibles.Contains(c.Id))
            .Select(c => c.Id).ToListAsync(cancellationToken);
        return new CarteraReglasAviso(centros, ocultos.ToHashSet());
    }
}

public sealed class ObtenerReglasAvisoInboundQueryHandler(
    IAutorizacionInbound autorizacionInbound, ISender mediador, IAlcanceDatosService alcanceDatos,
    IReglasAvisoInboundRepository repositorio, TimeProvider reloj)
    : IRequestHandler<ObtenerReglasAvisoInboundQuery, Result<ReglasAvisoDto>>
{
    public async Task<Result<ReglasAvisoDto>> Handle(ObtenerReglasAvisoInboundQuery request, CancellationToken cancellationToken)
    {
        if (!await autorizacionInbound.TieneAsync(CapacidadInbound.GestionarInbound, cancellationToken))
            return Result.Fallo<ReglasAvisoDto>(AutorizacionInboundErrores.SinCapacidad);
        if (!await mediador.Send(new LineaInboundVigenteQuery(), cancellationToken))
            return Result.Fallo<ReglasAvisoDto>(ConfiguracionInboundErrores.SinLineaInbound);

        var cartera = await CarteraReglasAviso.ObtenerAsync(alcanceDatos, repositorio, cancellationToken);
        if (cartera is null)
            return Result.Fallo<ReglasAvisoDto>(AutorizacionInboundErrores.SinCapacidad);

        var guardadas = await repositorio.Reglas.Include(r => r.Centros).ToListAsync(cancellationToken);
        var visibles = guardadas.Where(cartera.Incluye).ToList();
        var reglas = new List<ReglaAvisoDto>();
        foreach (var inicial in ReglaAvisoTenantInbound.DeSerieIniciales(DiaDeNegocio.Hoy(reloj)))
        {
            if (!guardadas.Any(r => r.DeSerie && r.Nombre == inicial.Nombre))
                reglas.Add(Proyectar(inicial, new(null, inicial.Nombre, 0), cartera));
        }

        foreach (var regla in visibles.Where(r => !r.Retirada).OrderByDescending(r => r.DeSerie).ThenBy(r => r.Nombre))
            reglas.Add(Proyectar(regla, new(regla.Id, null, regla.Revision), cartera));

        var ids = visibles.Select(r => r.Id).ToArray();
        var cambios = repositorio.Cambios.Where(c => ids.Contains(c.ReglaId));
        if (request.AntesDe is { } cursor)
            cambios = cambios.Where(c => c.FechaUtc < cursor.FechaUtc
                || (c.FechaUtc == cursor.FechaUtc && c.Id.CompareTo(cursor.Id) < 0));

        var pagina = await cambios.OrderByDescending(c => c.FechaUtc).ThenByDescending(c => c.Id)
            .Take(ObtenerReglasAvisoInboundQuery.TamanoPagina + 1).ToListAsync(cancellationToken);
        CursorAvisos? siguiente = null;
        if (pagina.Count > ObtenerReglasAvisoInboundQuery.TamanoPagina)
        {
            pagina.RemoveAt(pagina.Count - 1);
            siguiente = new(pagina[^1].FechaUtc, pagina[^1].Id);
        }

        var retiradas = visibles.Where(r => r.Retirada).ToDictionary(r => r.Id, r => r.Nombre);
        for (var i = 0; i < pagina.Count; i++)
            if (retiradas.TryGetValue(pagina[i].ReglaId, out var nombre))
                pagina[i] = pagina[i] with { NombreRetirada = nombre };

        return new ReglasAvisoDto(reglas, cartera.Centros, pagina, siguiente, cartera.VeTodos,
            await repositorio.CaducidadesDelTenantActualAsync(cancellationToken));
    }

    private static ReglaAvisoDto Proyectar(ReglaAvisoTenantInbound regla, ReferenciaReglaAviso referencia, CarteraReglasAviso cartera) =>
        new(referencia, new AjustesReglaAviso(
            regla.Nombre, regla.DeSerie, regla.Disparador, regla.DiasUmbral, regla.RepetirCadaDias,
            [.. regla.Estados.Select(e => (EstadoParaAvisoInbound)e)], regla.DiaResumen, false,
            regla.PorCorreo, regla.AlIniciarSesion, regla.TodosLosCentros,
            [.. regla.Centros.Where(c => cartera.Ids.Contains(c.CentroId)).Select(c => c.CentroId)], regla.Asunto, regla.Cuerpo),
            regla.Activa, cartera.SoloLectura(regla));
}
