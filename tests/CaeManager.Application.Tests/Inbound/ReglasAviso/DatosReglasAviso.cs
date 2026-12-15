using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Inbound.Configuracion;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Application.Tests.Inbound.ReglasAviso;

internal sealed class DatosReglasAviso : IReglasAvisoInboundRepository, IAutorizacionInbound, IUnitOfWork, IDescarteCambiosPendientes, ISender
{
    public bool Gestion { get; set; } = true;
    public bool Linea { get; set; } = true;
    public bool Conflicto { get; set; }
    public int Guardados { get; private set; }
    public int Descartes { get; private set; }
    public IAlcanceDatosService Cartera { get; set; } = new AlcanceDatosServiceFalso();
    public List<CentroReglaAvisoDto> Catalogo { get; } = [];
    public List<ReglaAvisoTenantInbound> Filas { get; } = [];
    public List<AvisoProgramadoInbound> Programados { get; } = [];
    public List<HechoParaAvisoInbound> Hechos { get; } = [];
    public Guid[]? ClientesEmpresariales { get; set; }
    public HashSet<Guid> CentrosFallidos { get; } = [];
    public List<Guid> CentrosConsultados { get; } = [];
    public int LotesConsultados { get; private set; }
    public Action? AlLeerLote { get; set; }
    public IQueryable<AvisoProgramadoInbound> Avisos => new TestAsyncQueryable<AvisoProgramadoInbound>(Programados.AsQueryable());
    public IQueryable<CentroAvisoAlInicioDto> CentrosConContrato(Guid tenantId, DateOnly hoy) =>
        Centros.Select(c => new CentroAvisoAlInicioDto { Id = c.Id, Nombre = c.Nombre, ClienteEmpresarialId = c.Id });

    public Task<Guid[]?> ClientesEmpresarialesDelDestinatarioAsync(
        Guid tenantId, Guid usuarioId, DateTimeOffset ahora, CancellationToken cancellationToken) =>
        Task.FromResult(ClientesEmpresariales);

    public bool CaducidadesActivas { get; set; } = true;
    public Task<bool> CaducidadesDelTenantActualAsync(CancellationToken cancellationToken) =>
        Task.FromResult(CaducidadesActivas);

    public Task<bool> CaducidadesActivasAsync(Guid tenantId, CancellationToken cancellationToken) => Task.FromResult(CaducidadesActivas);

    public Task<Dictionary<Guid, List<HechoParaAvisoInbound>>> HechosDeCentrosAsync(
        Guid tenantId, IReadOnlyList<CentroDeAvisosInbound> centros, DateTime ahoraUtc, CancellationToken cancellationToken)
    {
        LotesConsultados++;
        CentrosConsultados.AddRange(centros.Select(c => c.CentroId));
        AlLeerLote?.Invoke();
        var hechos = Hechos.ToLookup(h => h.CentroId);
        return Task.FromResult(centros.Where(c => !CentrosFallidos.Contains(c.CentroId))
            .ToDictionary(c => c.CentroId, c => hechos[c.CentroId].ToList()));
    }

    public List<CambioReglaAvisoDto> Historial { get; } = [];
    public IQueryable<CentroReglaAvisoDto> Centros => new TestAsyncQueryable<CentroReglaAvisoDto>(Catalogo.AsQueryable());
    public IQueryable<ReglaAvisoTenantInbound> Reglas => new TestAsyncQueryable<ReglaAvisoTenantInbound>(Filas.AsQueryable());
    public IQueryable<CambioReglaAvisoDto> Cambios => new TestAsyncQueryable<CambioReglaAvisoDto>(Historial.AsQueryable());

    public void Agregar(ReglaAvisoTenantInbound regla) => Filas.Add(regla);

    public Task<ReglaAvisoTenantInbound?> ObtenerParaEditarAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(Filas.SingleOrDefault(r => r.Id == id && !r.Retirada));

    public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) =>
        Task.FromResult(capacidad == CapacidadInbound.GestionarInbound && Gestion);

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        if (Conflicto) throw new DbUpdateConcurrencyException();
        return Task.FromResult(++Guardados);
    }

    public void DescartarCambiosPendientes() => Descartes++;

    public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        object? respuesta = request switch
        {
            LineaInboundVigenteQuery => Linea,
            ObtenerReglasAvisoInboundQuery consulta =>
                await new ObtenerReglasAvisoInboundQueryHandler(this, this, Cartera, this, TimeProvider.System)
                    .Handle(consulta, cancellationToken),
            GuardarReglaAvisoInboundCommand comando =>
                await new GuardarReglaAvisoInboundCommandHandler(this, this, Cartera, this, this, this, TimeProvider.System)
                    .Handle(comando, cancellationToken),
            _ => throw new NotSupportedException(),
        };
        return (TResponse)respuesta!;
    }

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
        throw new NotSupportedException();

    public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
