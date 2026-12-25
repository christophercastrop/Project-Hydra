using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El selector de Centros dice de quién es cada uno: su titular, la Empresa que entra en él y, a petición, la contratista
/// principal por la que entra subcontratada, solo ante quien la ve (misma regla que <c>PapelDeEntradaEnCentro</c>).
/// </summary>
public class ObtenerCentrosParaSelectorQueryTests
{
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly Empresa _titular = Empresa.CrearComoCliente("Titular SA", "B12345674", false, null, null);
    private readonly Empresa _contratista = Empresa.CrearComoCliente("Contratista principal SA", "B12345674", false, null, null);
    private readonly Empresa _empresa = new("Montajes SL", "B12345674");
    private readonly Centro _centro;
    private readonly RelacionEmpresarial _entrada;

    public ObtenerCentrosParaSelectorQueryTests()
    {
        _empresas.ListaEmpresas.AddRange([_titular, _contratista, _empresa]);
        _centro = new Centro(_titular.Id, _empresa.Id, "Centro Norte");
        _entrada = RelacionEmpresarial.Crear(_empresa.Id, _contratista.Id, DateTime.UtcNow);
        _centro.AnclarRelacionDeEntrada(_entrada).EsExitoso.Should().BeTrue();
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaRelacionesEmpresariales.Add(_entrada);
    }

    private async Task<CentroSelectorDto> UnicoAsync(bool conContratistaPrincipal, AlcanceDatosServiceFalso? alcance = null) =>
        (await new ObtenerCentrosParaSelectorQueryHandler(_centros, _empresas, alcance ?? new AlcanceDatosServiceFalso())
            .Handle(new ObtenerCentrosParaSelectorQuery(ConContratistaPrincipal: conContratistaPrincipal), CancellationToken.None))
        .Should().ContainSingle().Subject;

    [Fact]
    public async Task Cada_Centro_lleva_su_titular_y_la_Empresa_que_entra_en_el()
    {
        var centro = await UnicoAsync(conContratistaPrincipal: false);

        centro.ClienteEmpresarialId.Should().Be(_titular.Id);
        centro.EmpresaId.Should().Be(_empresa.Id);
        centro.ContratistaPrincipalId.Should().BeNull("solo se informa a quien la pide");
    }

    [Fact]
    public async Task A_peticion_lleva_la_contratista_principal_por_la_que_se_entra() =>
        (await UnicoAsync(conContratistaPrincipal: true)).ContratistaPrincipalId.Should().Be(_contratista.Id);

    [Fact]
    public async Task Una_relacion_de_entrada_cerrada_no_informa_contratista_principal()
    {
        _entrada.Cerrar(DateTime.UtcNow);

        (await UnicoAsync(conContratistaPrincipal: true)).ContratistaPrincipalId.Should().BeNull();
    }

    [Fact]
    public async Task Quien_no_ve_a_la_contratista_principal_o_no_es_del_lado_de_gestion_no_la_recibe()
    {
        var sinVerla = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [_titular.Id], centroIdsVisibles: [_centro.Id]);

        (await UnicoAsync(conContratistaPrincipal: true, sinVerla)).ContratistaPrincipalId.Should().BeNull();
        (await UnicoAsync(conContratistaPrincipal: true, new AlcanceDatosServiceFalso(ladoDeGestion: false)))
            .ContratistaPrincipalId.Should().BeNull();
    }
}
