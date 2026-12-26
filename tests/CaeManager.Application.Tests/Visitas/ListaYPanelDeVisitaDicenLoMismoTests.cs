using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Visitas;

/// <summary>
/// La fila del listado de Visitas y su panel de detalle usan la misma regla (<see cref="DocumentacionExigidaEnVisita"/>).
/// Antes la fila solo miraba los documentos que el Trabajador tenía: uno exigido que faltaba no contaba, y el Trabajador
/// salía listo en la fila y con documentación pendiente en el panel. Contextos falsos, sin Postgres.
/// </summary>
public class ListaYPanelDeVisitaDicenLoMismoTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();

    private readonly CentrosQueryContextFalso _centros = new();
    private readonly DocumentosQueryContextFalso _documentos = new();
    private readonly TiposContados _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly ConfiguracionQueryContextFalso _configuracion = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly VisitasContexto _visitas = new();

    private readonly Empresa _titular = Empresa.CrearComoCliente("Titular Demo SA", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
    private readonly Empresa _proveedora = new("Contratista Demo SL", "B12345674");
    private readonly Centro _centro;
    private readonly Trabajador _trabajador;
    private readonly TipoDocumento _aptitud;
    private readonly Visita _visita;

    public ListaYPanelDeVisitaDicenLoMismoTests()
    {
        _empresas.ListaEmpresas.AddRange([_titular, _proveedora]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        _aptitud = Tipo("Aptitud médica", RequisitoDocumental.Si);
        (_centro, _trabajador, _visita) = VisitaNueva("Nave Norte");
    }

    /// <summary>El defecto: con la aptitud en vigor y sin la formación exigida, la fila decía 1/1 y documentación completa.</summary>
    [Fact]
    public async Task Un_Trabajador_al_que_le_falta_un_documento_exigido_no_esta_listo_aunque_los_que_tiene_valgan()
    {
        Tipo("Formación en prevención", RequisitoDocumental.Si);
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Con_todo_lo_exigido_en_vigor_esta_listo()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);

        await ComprobarAsync(listos: 1, completa: true, EstadoDocumento.Vigente);
    }

    [Fact]
    public async Task El_plazo_del_Centro_cuenta_para_estar_listo_y_se_conserva_el_estado_del_Documento()
    {
        _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_aptitud.Id, _centro.Id, incluido: true, periodicidadEspecialMeses: 6));
        Documento(_aptitud, emitidoHaceDias: 240, venceEnDias: 125);

        await ComprobarAsync(listos: 0, completa: true, EstadoDocumento.Vigente);

        (await FilaAsync()).AlgunoNoLlegaAlFinal.Should().BeTrue("la fila tiene que decir por qué el Trabajador no está listo");
        (await PanelAsync()).Trabajadores.Single().Documentacion.Documentos.Where(DocumentacionExigidaEnVisita.NoLlegaAlFinal)
            .Should().ContainSingle().Which.VencimientoEnElCentro.Should().NotBeNull();
    }

    [Fact]
    public async Task Si_todo_cubre_hasta_el_ultimo_dia_la_fila_no_avisa_de_nada()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);

        await ComprobarAsync(listos: 1, completa: true, EstadoDocumento.Vigente);
        (await FilaAsync()).AlgunoNoLlegaAlFinal.Should().BeFalse();
    }

    [Fact]
    public async Task Un_documento_vencido_pesa_aunque_otro_del_mismo_Tipo_este_en_vigor()
    {
        Documento(_aptitud, emitidoHaceDias: 400, venceEnDias: -35);
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Vencido);
    }

    [Fact]
    public async Task Un_documento_vencido_de_un_Tipo_no_exigido_pesa_igual_en_los_dos()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        Documento(Tipo("Carné de carretillas", RequisitoDocumental.No), emitidoHaceDias: 400, venceEnDias: -5);

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Vencido);
    }

    [Fact]
    public async Task Un_Tipo_archivado_que_el_Centro_incluye_sigue_saliendo_como_que_falta_en_los_dos()
    {
        _aptitud.Archivar(null);
        _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_aptitud.Id, _centro.Id, incluido: true));

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Un_Tipo_que_el_Centro_excluye_no_cuenta_aunque_este_vencido()
    {
        _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_aptitud.Id, _centro.Id, incluido: false));
        Documento(_aptitud, emitidoHaceDias: 400, venceEnDias: -35);

        await ComprobarAsync(listos: 1, completa: true, EstadoDocumento.Vigente);
    }

    [Fact]
    public async Task Un_Tipo_que_solo_exige_este_Centro_cuenta_cuando_falta()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        var propio = Tipo("Acuse de normas del Centro", RequisitoDocumental.No);
        _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(propio.Id, _centro.Id, incluido: true));

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Un_Trabajador_con_un_Documento_por_vencer_que_cubre_la_Visita_esta_listo()
    {
        Documento(_aptitud, emitidoHaceDias: 340, venceEnDias: 20);

        await ComprobarAsync(listos: 1, completa: false, EstadoDocumento.Proximo);
    }

    [Fact]
    public async Task El_Documento_que_vence_el_ultimo_dia_cubre_la_Visita_hasta_que_se_alarga_un_dia()
    {
        _visita.Actualizar(Hoy.AddDays(1), Hoy.AddDays(3), null);
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 3);

        await ComprobarAsync(listos: 1, completa: false, EstadoDocumento.Urgente);

        _visita.Actualizar(_visita.FechaInicio, Hoy.AddDays(4), null);

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Urgente);
    }

    [Fact]
    public async Task Una_renuncia_no_cubre_lo_exigido()
    {
        _aptitud.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        var renuncia = Domain.Documentos.Documento.DeTrabajador(_trabajador.Id, _aptitud.Id, Hoy, VigenciaDocumento.NoCaduca);
        renuncia.EstablecerDatosAdicionales(_aptitud, horas: null, nivel: null, esRenuncia: true);
        _documentos.ListaDocumentos.Add(renuncia);

        await ComprobarAsync(listos: 0, completa: false, EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Sin_nada_exigido_un_Trabajador_sin_documentos_esta_listo()
    {
        _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(_aptitud.Id, _centro.Id, incluido: false));

        await ComprobarAsync(listos: 1, completa: true, EstadoDocumento.Vigente);
    }

    [Theory]
    [InlineData(TipoContratacion.CuentaAjena, 1, EstadoDocumento.Vigente)]
    [InlineData(TipoContratacion.Autonomo, 0, EstadoDocumento.Faltante)]
    public async Task Lo_que_se_exige_de_serie_depende_de_la_contratacion_del_Trabajador(TipoContratacion contratacion, int listos, EstadoDocumento peor)
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        Tipo("Recibo de autónomo", RequisitoDocumental.Si).EstablecerTiposContratacionDeSerie(TiposContratacion.Autonomo);
        _trabajador.CambiarTipoContratacion(contratacion);

        await ComprobarAsync(listos, completa: listos == 1, peor);
    }

    [Fact]
    public async Task Un_Centro_sin_gestion_CAE_no_echa_nada_en_falta()
    {
        _centro.EstablecerGestionCae(ModalidadGestionCae.SinGestionCae);

        await ComprobarAsync(listos: 1, completa: true, EstadoDocumento.Vigente);
    }

    [Fact]
    public async Task Lo_que_falta_de_la_Empresa_deja_la_documentacion_incompleta_sin_quitar_al_Trabajador_de_los_listos()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        _tipos.Datos.ListaTiposDocumento.Add(new TipoDocumento("Seguro de responsabilidad civil", vigenciaMeses: null,
            aplicaVencimientoAutomatico: false, orden: 9, AmbitoAplicacion.Empresa, RequisitoDocumental.Si));

        await ComprobarAsync(listos: 1, completa: false, EstadoDocumento.Faltante);
    }

    [Fact]
    public async Task Un_Trabajador_eliminado_no_cuenta_como_listo_ni_deja_la_documentacion_completa()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        _visitas.Vinculos.Add(new VisitaTrabajador(_visita.Id, Guid.NewGuid()));

        var fila = await FilaAsync();

        fila.TotalTrabajadores.Should().Be(2);
        fila.TrabajadoresListos.Should().Be(1);
        fila.DocumentacionCompleta.Should().BeFalse();
        fila.PeorEstadoDocumental.Should().Be(EstadoDocumento.SinConfirmar);
        (await PanelAsync()).TrabajadoresNoEncontrados.Should().Be(1, "control: el panel lo cuenta aparte");
    }

    /// <summary>Cada Centro con su propia exigencia en la misma página: ni se mezclan ni cuestan una lectura por fila.</summary>
    [Fact]
    public async Task Las_lecturas_no_crecen_con_las_Visitas_y_cada_fila_usa_las_exigencias_de_su_Centro()
    {
        Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300);
        await FilasAsync();
        var (tiposConUna, documentosConUna) = (_tipos.Lecturas, _documentos.LecturasDeDocumentos);

        var soloDelSur = Tipo("Acuse de normas del Centro", RequisitoDocumental.No);
        for (var i = 0; i < 5; i++)
        {
            var (centro, trabajador, _) = VisitaNueva($"Nave Sur {i}");
            Documento(_aptitud, emitidoHaceDias: 30, venceEnDias: 300, trabajador);
            _tipos.Datos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(soloDelSur.Id, centro.Id, incluido: true));
        }

        var filas = await FilasAsync();

        filas.Should().HaveCount(6);
        filas.Single(f => f.Id == _visita.Id).TrabajadoresListos.Should().Be(1);
        filas.Where(f => f.Id != _visita.Id).Should().OnlyContain(f => f.TrabajadoresListos == 0 && !f.DocumentacionCompleta);
        tiposConUna.Should().Be(2, "Tipos de documento y lo que fija cada Centro");
        documentosConUna.Should().Be(2, "los de Empresa y los de Trabajador");
        (_tipos.Lecturas - tiposConUna).Should().Be(tiposConUna);
        (_documentos.LecturasDeDocumentos - documentosConUna).Should().Be(documentosConUna);
    }

    private async Task ComprobarAsync(int listos, bool completa, EstadoDocumento peor)
    {
        var fila = await FilaAsync();
        var panel = await PanelAsync();

        fila.TrabajadoresListos.Should().Be(listos);
        fila.DocumentacionCompleta.Should().Be(completa);
        fila.PeorEstadoDocumental.Should().Be(peor);

        panel.Trabajadores.Count(t => DocumentacionExigidaEnVisita.EstaListo(t.Documentacion)).Should().Be(listos, "la fila y el panel dicen lo mismo");
        panel.Trabajadores.Select(t => t.Documentacion).Prepend(panel.Empresa).All(DocumentacionExigidaEnVisita.EnRegla).Should().Be(completa);
        panel.Trabajadores.Select(t => t.Documentacion.PeorEstado).Prepend(panel.Empresa.PeorEstado)
            .MinBy(SeveridadEstadoDocumento.Rango).Should().Be(peor);
    }

    private TipoDocumento Tipo(string nombre, RequisitoDocumental requerido)
    {
        var tipo = new TipoDocumento(nombre, vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1, AmbitoAplicacion.Trabajador, requerido);
        _tipos.Datos.ListaTiposDocumento.Add(tipo);
        return tipo;
    }

    private void Documento(TipoDocumento tipo, int emitidoHaceDias, int venceEnDias, Trabajador? trabajador = null) =>
        _documentos.ListaDocumentos.Add(Domain.Documentos.Documento.DeTrabajador(
            (trabajador ?? _trabajador).Id, tipo.Id, Hoy.AddDays(-emitidoHaceDias), VigenciaDocumento.VenceEl(Hoy.AddDays(venceEnDias))));

    private (Centro, Trabajador, Visita) VisitaNueva(string nombreCentro)
    {
        var centro = new Centro(_titular.Id, _proveedora.Id, nombreCentro);
        var trabajador = Trabajador.DeEmpresa(_proveedora.Id, "Ana", "Garcia", "12345678Z");
        var visita = new Visita(centro.Id, Hoy.AddDays(3), Hoy.AddDays(3), null);
        _centros.ListaCentros.Add(centro);
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _visitas.Lista.Add(visita);
        _visitas.Vinculos.Add(new VisitaTrabajador(visita.Id, trabajador.Id));
        return (centro, trabajador, visita);
    }

    private async Task<VisitaListaDto> FilaAsync() => (await FilasAsync()).Should().ContainSingle().Subject;

    private async Task<IReadOnlyList<VisitaListaDto>> FilasAsync() =>
        (await new ObtenerVisitasQueryHandler(_centros, _configuracion, _documentos, _empresas, _tipos, _visitas, new AlcanceDatosServiceFalso(), _trabajadores)
            .Handle(new ObtenerVisitasQuery(null, true, null), CancellationToken.None)).Elementos.ToList();

    private async Task<DocumentacionVisitaDto> PanelAsync() =>
        (await new ObtenerDocumentacionVisitaQueryHandler(
                _visitas, _centros, _documentos, _tipos, _trabajadores, _empresas, _configuracion, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerDocumentacionVisitaQuery(_visita.Id), CancellationToken.None))!;

    private sealed class VisitasContexto : IVisitasQueryContext
    {
        public List<Visita> Lista { get; } = [];
        public List<VisitaTrabajador> Vinculos { get; } = [];
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(Lista.AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => new TestAsyncQueryable<VisitaTrabajador>(Vinculos.AsQueryable());
    }

    /// <summary>Cuenta cada conjunto abierto; el manejador abre uno por consulta.</summary>
    private sealed class TiposContados : ITiposDocumentoQueryContext
    {
        public TiposDocumentoQueryContextFalso Datos { get; } = new();
        public int Lecturas { get; private set; }

        public IQueryable<TipoDocumento> TiposDocumento => Contar(Datos.TiposDocumento);
        public IQueryable<TipoDocumentoCentro> TiposDocumentoCentros => Contar(Datos.TiposDocumentoCentros);
        public IQueryable<TipoDocumentoAlias> TiposDocumentoAlias => Contar(Datos.TiposDocumentoAlias);
        public IQueryable<ConfiguracionIaDocumentoCliente> ConfiguracionesIaDocumentoCliente => Contar(Datos.ConfiguracionesIaDocumentoCliente);
        public IQueryable<ToleranciaDocumentoClienteEmpresarial> ToleranciasDocumentoClienteEmpresarial => Contar(Datos.ToleranciasDocumentoClienteEmpresarial);

        private IQueryable<T> Contar<T>(IQueryable<T> conjunto)
        {
            Lecturas++;
            return conjunto;
        }
    }
}
