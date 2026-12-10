using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.InformacionCentro;

/// <summary>
/// Los Centros de «Añadir documento» (Codex, ronda 1 de la PR 3 de B-29): con el criterio del Command que publica y dentro del
/// ámbito de petición de Inbound, que es lo que da Centros al Gestor CAE de un Operador CAE externo con papel Inbound.
/// </summary>
public class ObtenerCentrosParaPublicarInformacionQueryTests
{
    private readonly Guid _tce = Guid.NewGuid();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly Centro _norte;
    private readonly Centro _sur;

    public ObtenerCentrosParaPublicarInformacionQueryTests()
    {
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        _norte = TenantDeEntidad.Fijar(new Centro(cliente.Id, cliente.Id, "Nave norte"), _tce);
        _sur = TenantDeEntidad.Fijar(new Centro(cliente.Id, cliente.Id, "Almacén sur"), _tce);
        _centros.ListaCentros.Add(_norte);
        _centros.ListaCentros.Add(_sur);
    }

    private ObtenerCentrosParaPublicarInformacionQueryHandler Handler(IAutorizacionInbound puerta, IAlcanceDatosService alcance) =>
        new(puerta, alcance, _centros);

    [Fact]
    public async Task Con_Gestionar_da_los_Centros_del_alcance_de_gestion_ordenados_por_nombre()
    {
        var todos = await Handler(new AutorizacionInboundQuePermite(), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerCentrosParaPublicarInformacionQuery(), CancellationToken.None);
        todos!.Select(c => c.Nombre).Should().Equal("Almacén sur", "Nave norte");

        var acotado = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_norte.Id, _sur.Id],
            centroIdsParaGestion: [_norte.Id]);
        var gestion = await Handler(new AutorizacionInboundQuePermite(), acotado)
            .Handle(new ObtenerCentrosParaPublicarInformacionQuery(), CancellationToken.None);
        gestion!.Select(c => c.Id).Should().Equal([_norte.Id], "solo los Centros en los que el Command publicaría");
    }

    [Fact]
    public async Task Cada_Centro_pasa_el_criterio_del_Command_ademas_de_la_lista_de_gestion()
    {
        // La lista de gestión deja pasar los dos Centros (acceso total), pero el criterio Centro a Centro del Command
        // (CentroParaGestionVisibleAsync) no da ninguno en Comunicaciones de solo Inbound: sin ese filtro, el test falla.
        IReadOnlyList<CentroParaPublicarInformacionDto>? centros;
        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
        {
            centros = await Handler(new AutorizacionInboundQuePermite(), new AlcanceDatosServiceFalso())
                .Handle(new ObtenerCentrosParaPublicarInformacionQuery(), CancellationToken.None);
        }

        centros.Should().NotBeNull().And.BeEmpty("el selector ofrece solo los Centros en los que el Command publicaría");
    }

    [Fact]
    public async Task Sin_Gestionar_no_ofrece_la_publicacion()
    {
        var sinGestionar = await Handler(new AutorizacionInboundSoloCon(CapacidadInbound.LeerInbound), new AlcanceDatosServiceFalso())
            .Handle(new ObtenerCentrosParaPublicarInformacionQuery(), CancellationToken.None);

        sinGestionar.Should().BeNull("con papel Outbound o con un rol sin escritura no hay publicación que ofrecer");
    }

    [Fact]
    public async Task Corre_dentro_del_ambito_de_Inbound_y_el_selector_del_Nucleo_no()
    {
        bool? inbound = null;
        await new AmbitoInboundBehavior<ObtenerCentrosParaPublicarInformacionQuery, IReadOnlyList<CentroParaPublicarInformacionDto>?>().Handle(
            new ObtenerCentrosParaPublicarInformacionQuery(),
            _ =>
            {
                inbound = AmbitoPeticionInbound.Activo;
                return Task.FromResult<IReadOnlyList<CentroParaPublicarInformacionDto>?>([]);
            },
            CancellationToken.None);
        inbound.Should().BeTrue("el alcance de gestión del papel Inbound solo existe dentro de una petición de Inbound");

        bool? nucleo = null;
        await new AmbitoInboundBehavior<ObtenerCentrosParaSelectorQuery, IReadOnlyList<CentroSelectorDto>>().Handle(
            new ObtenerCentrosParaSelectorQuery(),
            _ =>
            {
                nucleo = AmbitoPeticionInbound.Activo;
                return Task.FromResult<IReadOnlyList<CentroSelectorDto>>([]);
            },
            CancellationToken.None);
        nucleo.Should().BeFalse("por eso el selector del Núcleo no da Centros con papel Inbound");
    }

    private sealed class AutorizacionInboundSoloCon(CapacidadInbound concedida) : IAutorizacionInbound
    {
        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken) => Task.FromResult(capacidad == concedida);
    }
}
