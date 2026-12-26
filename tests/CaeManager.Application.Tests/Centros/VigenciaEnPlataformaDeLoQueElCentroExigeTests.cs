using CaeManager.Application.Centros;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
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
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// La vigencia vencida en la Plataforma CAE solo bloquea por un tipo que el Centro exige hoy (decisión del 2026-12-25).
/// Las pruebas «sigue bloqueando» son el control: cada forma de exigir conserva la causa.
/// </summary>
public class VigenciaEnPlataformaDeLoQueElCentroExigeTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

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
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;

    public VigenciaEnPlataformaDeLoQueElCentroExigeTests()
    {
        _centro = new Centro(_titular.Id, _proveedora.Id, "Nave Norte");
        _centros.ListaCentros.Add(_centro);
        _empresas.ListaEmpresas.AddRange([_titular, _proveedora]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        _trabajador = Trabajador.DeEmpresa(_proveedora.Id, "Ana", "Demo", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(_trabajador);
        _asignaciones.ListaAsignaciones.Add(new Asignacion(_trabajador.Id, _centro.Id, Hoy.AddDays(-10)));
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Un_tipo_incluido_en_el_Centro_sigue_bloqueando(AmbitoAplicacion ambito)
    {
        var tipo = Tipo(ambito, RequisitoDocumental.No);
        Fila(tipo, incluido: true);
        VencidoEnPlataforma(tipo);

        (await BloqueaPorPlataformaAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Un_tipo_pedido_por_defecto_y_sin_fila_del_Centro_sigue_bloqueando(AmbitoAplicacion ambito)
    {
        VencidoEnPlataforma(Tipo(ambito, RequisitoDocumental.Si));

        (await BloqueaPorPlataformaAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Un_tipo_que_el_Centro_dejo_de_exigir_no_bloquea(AmbitoAplicacion ambito)
    {
        var tipo = Tipo(ambito, RequisitoDocumental.Si);
        Fila(tipo, incluido: false);
        VencidoEnPlataforma(tipo);

        (await BloqueaPorPlataformaAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Un_tipo_opcional_sin_fila_del_Centro_no_bloquea(AmbitoAplicacion ambito)
    {
        VencidoEnPlataforma(Tipo(ambito, RequisitoDocumental.No));

        (await BloqueaPorPlataformaAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Un_tipo_cuya_serie_no_pide_la_contratacion_del_Trabajador_no_bloquea()
    {
        var tipo = Tipo(AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        tipo.EstablecerTiposContratacionDeSerie(TiposContratacion.Autonomo);
        VencidoEnPlataforma(tipo);

        (await BloqueaPorPlataformaAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lo_que_pide_un_evento_del_Centro_sigue_bloqueando_aunque_el_Centro_no_lo_incluya(bool conAsignacion)
    {
        if (!conAsignacion)
            _asignaciones.ListaAsignaciones.Clear();
        var tipo = Tipo(AmbitoAplicacion.Trabajador, RequisitoDocumental.No);
        Fila(tipo, incluido: false);
        var evento = Proyecto.Crear(_titular.Id, _centro.Id, "Evento Demo", Hoy.AddDays(-1), Hoy.AddDays(30), null, TipoProyecto.Evento);
        _proyectos.ListaProyectos.Add(evento);
        _proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, _trabajador.Id, Hoy.AddDays(-1)));
        _proyectos.ListaProyectosRequisitos.Add(new ProyectoRequisito(evento.Id, tipo.Id));
        VencidoEnPlataforma(tipo);

        (await BloqueaPorPlataformaAsync()).Should().BeTrue();
    }

    private async Task<bool> BloqueaPorPlataformaAsync() =>
        (await new CalculoEstadoCentroService(
            _centros, _documentos, _tipos, _trabajadores, _asignaciones, _configuracion, _empresas, _proyectos, _proyectos)
            .CalcularAsync([_centro.Id], CancellationToken.None))[_centro.Id]
        .Causas.Any(c => c.Bloqueante && c.Descripcion.EndsWith("vencido en la plataforma", StringComparison.Ordinal));

    private TipoDocumento Tipo(AmbitoAplicacion ambito, RequisitoDocumental requerido)
    {
        var tipo = new TipoDocumento("Requisito Demo", vigenciaMeses: 12, aplicaVencimientoAutomatico: false, orden: 1, ambito, requerido);
        _tipos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private void Fila(TipoDocumento tipo, bool incluido) =>
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, _centro.Id, incluido: incluido));

    private void VencidoEnPlataforma(TipoDocumento tipo)
    {
        var emision = Hoy.AddMonths(-6);
        var vigencia = VigenciaDocumento.VenceEl(Hoy.AddDays(200));
        var documento = tipo.AmbitoAplicacion == AmbitoAplicacion.Empresa
            ? Documento.DeEmpresa(_proveedora.Id, tipo.Id, emision, vigencia)
            : Documento.DeTrabajador(_trabajador.Id, tipo.Id, emision, vigencia);
        _documentos.ListaDocumentos.Add(documento);

        var proveedor = new ProveedorPlataformaCae("dokify", "Dokify");
        var canal = CanalGestionDocumental.DePlataforma(_centro.Id, "Portal Norte", proveedor.Id, null, null, null);
        _centros.ListaCanalesGestionDocumental.Add(canal);
        var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
        acreditacion.MarcarSubida();
        acreditacion.MarcarAceptada(VigenciaEnPlataforma.VenceEl(Hoy.AddDays(-1)));
        _documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
    }
}
