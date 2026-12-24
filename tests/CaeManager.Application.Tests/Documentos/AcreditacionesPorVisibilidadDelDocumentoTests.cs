using CaeManager.Application.Documentos.Queries.ObtenerAcreditacionesPorProveedor;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Documentos;

/// <summary>
/// <see cref="ObtenerAcreditacionesPorProveedorQuery"/> devuelve una acreditación si quien mira alcanza el Centro de su canal
/// y también el Documento que se acredita: el Trabajador visible o la Empresa en alcance de gestión, la misma regla que
/// las escrituras sobre la acreditación.
/// </summary>
public class AcreditacionesPorVisibilidadDelDocumentoTests
{
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly CentrosQueryContextFalso _centros = new();
    private readonly ProveedoresPlataformaCaeQueryContextFalso _proveedores = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TipoDocumento _tipo = new("Certificado", null, false, 1, AmbitoAplicacion.Empresa, RequisitoDocumental.Si);
    private readonly Centro _centro = new(Guid.NewGuid(), Guid.NewGuid(), "Centro de Trabajo");
    private readonly CanalGestionDocumental _canal;

    private readonly Guid _trabajadorVisible = Guid.NewGuid();
    private readonly Guid _empresaVisible = Guid.NewGuid();
    private readonly Guid _deTrabajadorVisible;
    private readonly Guid _deOtroTrabajador;
    private readonly Guid _deEmpresaVisible;
    private readonly Guid _deOtraEmpresa;

    public AcreditacionesPorVisibilidadDelDocumentoTests()
    {
        var proveedor = new ProveedorPlataformaCae("dokify", "Dokify");
        _canal = CanalGestionDocumental.DePlataforma(_centro.Id, "Portal", proveedor.Id, "https://portal.ejemplo.test", null, null);
        _proveedores.ListaProveedores.Add(proveedor);
        _centros.ListaCentros.Add(_centro);
        _centros.ListaCanalesGestionDocumental.Add(_canal);
        _tipos.ListaTiposDocumento.Add(_tipo);

        _deTrabajadorVisible = Sembrar(DeTrabajador(_trabajadorVisible));
        _deOtroTrabajador = Sembrar(DeTrabajador(Guid.NewGuid()));
        _deEmpresaVisible = Sembrar(DeEmpresa(_empresaVisible));
        _deOtraEmpresa = Sembrar(DeEmpresa(Guid.NewGuid()));
    }

    [Fact]
    public async Task Con_el_Centro_en_alcance_solo_salen_las_de_Documentos_visibles()
    {
        var resultado = await AcreditacionesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_centro.Id], trabajadorIdsVisibles: [_trabajadorVisible], empresaIdsParaGestion: [_empresaVisible]));

        resultado.Should().BeEquivalentTo([_deTrabajadorVisible, _deEmpresaVisible]);
    }

    [Fact]
    public async Task El_Documento_de_Empresa_exige_alcance_de_gestion_y_no_solo_de_lectura()
    {
        var resultado = await AcreditacionesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_centro.Id], trabajadorIdsVisibles: [_trabajadorVisible],
            empresaIdsVisibles: [_empresaVisible], empresaIdsParaGestion: []));

        resultado.Should().BeEquivalentTo([_deTrabajadorVisible]);
    }

    [Fact]
    public async Task Sin_ningun_titular_visible_no_sale_ninguna()
    {
        var resultado = await AcreditacionesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [_centro.Id], trabajadorIdsVisibles: [], empresaIdsParaGestion: []));

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_el_Documento_visible_pero_el_Centro_fuera_de_alcance_no_sale()
    {
        var resultado = await AcreditacionesAsync(new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            centroIdsParaGestion: [], trabajadorIdsVisibles: [_trabajadorVisible], empresaIdsParaGestion: [_empresaVisible]));

        resultado.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_restriccion_de_alcance_salen_todas()
    {
        var resultado = await AcreditacionesAsync(new AlcanceDatosServiceFalso());

        resultado.Should().BeEquivalentTo([_deTrabajadorVisible, _deOtroTrabajador, _deEmpresaVisible, _deOtraEmpresa]);
    }

    private async Task<List<Guid>> AcreditacionesAsync(AlcanceDatosServiceFalso alcance)
    {
        var handler = new ObtenerAcreditacionesPorProveedorQueryHandler(
            _documentos, _centros, _proveedores, new TrabajadoresQueryContextFalso(), new EmpresasQueryContextFalso(), _tipos,
            alcance, new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"));

        return (await handler.Handle(new ObtenerAcreditacionesPorProveedorQuery(), CancellationToken.None))
            .SelectMany(p => p.Clientes).SelectMany(c => c.Documentos).Select(d => d.AcreditacionId).ToList();
    }

    private Documento DeTrabajador(Guid trabajadorId) =>
        Documento.DeTrabajador(trabajadorId, _tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);

    private Documento DeEmpresa(Guid empresaId) =>
        Documento.DeEmpresa(empresaId, _tipo.Id, new DateOnly(2026, 1, 1), VigenciaDocumento.NoCaduca);

    private Guid Sembrar(Documento documento)
    {
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, _canal.Id);
        _documentos.ListaDocumentos.Add(documento);
        _documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
        return acreditacion.Id;
    }
}
