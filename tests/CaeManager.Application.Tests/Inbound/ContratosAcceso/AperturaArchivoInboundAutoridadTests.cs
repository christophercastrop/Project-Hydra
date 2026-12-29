using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ContratosAcceso;

public class AperturaArchivoInboundAutoridadTests
{
    [Fact]
    public async Task Un_Gestor_CAE_sin_visibilidad_del_contrato_no_abre_el_original()
    {
        var tec = Guid.NewGuid();
        var contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DiaDeNegocio.Hoy(), null, null);
        contrato.VincularTenantContratista(tec);
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(contrato);
        var consulta = new ObtenerArchivoInboundQuery(contrato.Id, Guid.NewGuid());
        var referencia = $"{tec:N}/original.pdf";
        var lector = new Lector(new ArchivoInboundDto(consulta.DocumentoId, tec, referencia, false));
        var originales = new AlmacenOriginalesInboundFalso();
        originales.Archivos[(tec, referencia)] = [1, 2, 3];
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae");

        ObtenerArchivoInboundQueryHandler Apertura(Guid clienteEmpresarialVisible) =>
            new(contratos, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [clienteEmpresarialVisible]),
                usuario, lector, originales, new AutorizacionInboundQuePermite(),
                new SinDecisionesInboundFalso(), new SinDecisionesInboundFalso());

        // La visibilidad efectiva ya está resuelta. No se deduce de la ausencia de Asignación de Cartera.
        (await Apertura(Guid.NewGuid()).Handle(consulta, CancellationToken.None)).Should().BeNull();
        lector.Aperturas.Should().BeEmpty();
        originales.Aperturas.Should().BeEmpty();

        var abierto = await Apertura(contrato.ClienteEmpresarialId).Handle(consulta, CancellationToken.None);
        abierto!.Contenido.Should().Equal(1, 2, 3);
        lector.Aperturas.Should().Equal((contrato.Id, consulta.DocumentoId));
        originales.Aperturas.Should().Equal((tec, referencia));
    }

    private sealed class Lector(ArchivoInboundDto archivo) : ILectorDocumentosInbound
    {
        public List<(Guid Contrato, Guid Documento)> Aperturas { get; } = [];

        public Task<ArchivoInboundDto?> ArchivoAutorizadoAsync(Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default)
        {
            Aperturas.Add((contratoAccesoId, documentoId));
            return Task.FromResult<ArchivoInboundDto?>(archivo);
        }

        public Task<AutorizacionInboundDto?> AutorizacionDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La apertura no consulta la autorización por separado.");

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
            IReadOnlyCollection<Guid> contratoAccesoIds, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La apertura no solicita el listado agrupado.");

        public Task<IReadOnlyList<DocumentoInboundDto>> DocumentosAutorizadosAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La apertura no solicita el listado.");
    }
}
