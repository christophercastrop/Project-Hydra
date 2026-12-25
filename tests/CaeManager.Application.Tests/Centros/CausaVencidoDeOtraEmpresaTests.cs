using CaeManager.Application.Centros;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Tests.Visitas;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El documento de Empresa vencido de una Empresa con Trabajadores asignados que no es la del Centro es causa de su estado,
/// solo si el Centro exige el tipo. Contextos falsos, sin Postgres: lo que se prueba es la regla de Application.
/// </summary>
public class CausaVencidoDeOtraEmpresaTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly DateOnly Ayer = Hoy.AddDays(-1);

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly AsignacionesQueryContextFalso _asignaciones = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly ProyectosQueryContextFalso _proyectos = new();

    private readonly Empresa _titular = Empresa.CrearComoCliente("Titular Demo SA", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _proveedora = new("Contratista Demo SL", "B12345674");
    private readonly Empresa _subcontrata = Empresa.CrearComoSubcontrata("Subcontrata Demo SL", "B12345674", "Estandar");
    private readonly Centro _centro;

    // No se pide por defecto: lo exige (o no) cada Centro.
    private readonly TipoDocumento _seguro = new(
        "Seguro de responsabilidad civil", vigenciaMeses: 12, aplicaVencimientoAutomatico: false, orden: 1,
        AmbitoAplicacion.Empresa, RequisitoDocumental.No);

    public CausaVencidoDeOtraEmpresaTests()
    {
        _centro = new Centro(_titular.Id, _proveedora.Id, "Nave Norte");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.AddRange([_titular, _proveedora, _subcontrata]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        _tipos.ListaTiposDocumento.Add(_seguro);
        Asignar(_subcontrata, "Luis", "77189989B");
    }

    [Fact]
    public async Task El_documento_vencido_de_la_Subcontrata_pone_el_Centro_vencido_aunque_el_Centro_fije_mas_meses_y_falte_subirlo()
    {
        Exigir(periodicidadEspecialMeses: 24);
        var documento = ConDocumento(_subcontrata, Ayer);
        FaltaSubirlo(documento);

        var resultado = await CalcularAsync();

        resultado.Estado.Should().Be(EstadoCentro.Vencido);
        var causa = resultado.Causas.Should().ContainSingle("el vencido sustituye al pendiente de subir, no se suma a él").Subject;
        causa.Descripcion.Should().Be("Seguro de responsabilidad civil — Subcontrata Demo SL");
        causa.Estado.Should().Be(EstadoDocumento.Vencido);
        causa.Ambito.Should().Be(AmbitoCausa.Empresa);
        causa.Bloqueante.Should().BeFalse();
        causa.PendienteEnPlataforma.Should().BeFalse();
        causa.DocumentoId.Should().Be(documento.Id);
        causa.TipoDocumentoId.Should().Be(_seguro.Id);
        causa.FechaVencimiento.Should().Be(Ayer);
        causa.OtraEmpresaId.Should().Be(_subcontrata.Id);
        ObtenerCentrosQueryHandler.Desglosar(resultado).Vencidas.Should().ContainSingle()
            .Which.OtraEmpresaId.Should().Be(_subcontrata.Id, "la lista no debe atribuirlo a la Empresa del Centro");
    }

    [Fact]
    public async Task Mientras_el_documento_vale_el_Centro_sigue_pendiente_de_subirlo()
    {
        Exigir(periodicidadEspecialMeses: 24);
        FaltaSubirlo(ConDocumento(_subcontrata, Hoy.AddDays(200)));

        var resultado = await CalcularAsync();

        resultado.Causas.Should().ContainSingle().Which.PendienteEnPlataforma.Should().BeTrue();
    }

    [Fact]
    public async Task Tambien_es_causa_en_un_Centro_sin_periodicidad_propia()
    {
        Exigir(periodicidadEspecialMeses: null);
        ConDocumento(_subcontrata, Ayer);

        var resultado = await CalcularAsync();

        resultado.Estado.Should().Be(EstadoCentro.Vencido);
        resultado.Causas.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_tipo_que_el_Centro_no_exige_no_da_causa(bool excluidoExpresamente)
    {
        if (excluidoExpresamente)
            _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_seguro.Id, _centro.Id, incluido: false));
        ConDocumento(_subcontrata, Ayer);

        var resultado = await CalcularAsync();

        resultado.Causas.Should().BeEmpty();
        resultado.Estado.Should().NotBe(EstadoCentro.Vencido);
    }

    [Fact]
    public async Task Lo_que_esta_por_vencer_en_otra_Empresa_no_es_causa_del_Centro()
    {
        Exigir(periodicidadEspecialMeses: 24);
        ConDocumento(_subcontrata, Hoy);

        (await CalcularAsync()).Causas.Should().BeEmpty();
    }

    [Fact]
    public async Task La_copia_vencida_no_cuenta_si_la_Empresa_ya_tiene_una_vigente()
    {
        Exigir(periodicidadEspecialMeses: null);
        ConDocumento(_subcontrata, Ayer);
        ConDocumento(_subcontrata, Hoy.AddDays(300));

        (await CalcularAsync()).Causas.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_Asignacion_activa_la_otra_Empresa_no_cuenta()
    {
        Exigir(periodicidadEspecialMeses: null);
        ConDocumento(_subcontrata, Ayer);
        _asignaciones.ListaAsignaciones.Single().DarDeBaja(Ayer);

        (await CalcularAsync()).Causas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_vencido_de_la_Empresa_del_Centro_no_se_duplica_por_tener_Trabajadores_asignados()
    {
        Exigir(periodicidadEspecialMeses: 24);
        Asignar(_proveedora, "Ana", "12345678Z");
        ConDocumento(_proveedora, Ayer);

        var causa = (await CalcularAsync()).Causas.Should().ContainSingle().Subject;
        causa.Descripcion.Should().Be("Seguro de responsabilidad civil — Empresa");
        causa.OtraEmpresaId.Should().BeNull("es la Empresa del Centro");
    }

    [Fact]
    public async Task Dos_Trabajadores_de_la_misma_Subcontrata_dan_una_sola_causa()
    {
        Exigir(periodicidadEspecialMeses: null);
        Asignar(_subcontrata, "Eva", "12345678Z");
        ConDocumento(_subcontrata, Ayer);

        (await CalcularAsync()).Causas.Should().ContainSingle();
    }

    private async Task<ResultadoEstadoCentro> CalcularAsync() =>
        (await new CalculoEstadoCentroService(
            _centros, _documentos, _tipos, _trabajadores, _asignaciones, _configuracion, _empresas, _proyectos, _proyectos)
            .CalcularAsync([_centro.Id], CancellationToken.None))[_centro.Id];

    private void Asignar(Empresa empresa, string nombre, string dni)
    {
        // Como en producción: el Trabajador de una Subcontrata lleva SubcontrataId, no EmpresaId.
        var trabajador = empresa == _subcontrata
            ? Trabajador.DeSubcontrata(empresa.Id, nombre, "Demo", dni)
            : Trabajador.DeEmpresa(empresa.Id, nombre, "Demo", dni);
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, _centro.Id, Hoy.AddDays(-10)));
    }

    private void Exigir(int? periodicidadEspecialMeses) =>
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(
            _seguro.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: periodicidadEspecialMeses));

    private Documento ConDocumento(Empresa empresa, DateOnly vencimiento)
    {
        var documento = Documento.DeEmpresa(
            empresa.Id, _seguro.Id, vencimiento.AddMonths(-12), VigenciaDocumento.VenceEl(vencimiento));
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }

    private void FaltaSubirlo(Documento documento)
    {
        var proveedor = new ProveedorPlataformaCae("dokify", "Dokify");
        var canal = CanalGestionDocumental.DePlataforma(_centro.Id, "Portal Norte", proveedor.Id, null, null, null);
        _centros.ListaCanalesGestionDocumental.Add(canal);
        _documentos.ListaAcreditacionesDocumentoPlataforma.Add(new AcreditacionDocumentoPlataforma(documento.Id, canal.Id));
    }
}
