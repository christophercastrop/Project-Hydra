using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Application.Documentos.Queries.ObtenerFichaDocumento360;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.Reportes;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Tests.Visitas;
using CaeManager.Application.Trabajadores.Queries.ObtenerDocumentacionPorCentroDeTrabajador;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Proyectos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Centros;

/// <summary>
/// El estado y el porcentaje de un Centro usan la fecha que vale en ese Centro (decisión de Chris, 2026-12-24). Hay dos Centros
/// iguales: el Norte pide renovar a los seis meses y el Sur, sin plazo propio, es el control.
/// </summary>
public class EstadoDelCentroConSuPlazoTests
{
    private const int Plazo = 6;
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
    private readonly Empresa _otra = new("Otra Contratista Demo SL", "B12345674");
    private readonly Centro _norte;
    private readonly Centro _sur;
    private readonly Trabajador _trabajador;

    public EstadoDelCentroConSuPlazoTests()
    {
        _norte = new Centro(_titular.Id, _proveedora.Id, "Nave Norte");
        _sur = new Centro(_titular.Id, _proveedora.Id, "Nave Sur");
        _centros.ListaCentros.AddRange([_norte, _sur]);
        _empresas.ListaEmpresas.AddRange([_titular, _proveedora, _otra]);
        _configuracion.ListaParametrosSistema.Add(new ParametroSistema(umbralAmbarDias: 30, umbralRojoDias: 7));
        _trabajador = Asignado(_proveedora);
    }

    public enum Titular { Trabajador, EmpresaDelCentro, OtraEmpresa }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_rechazo_y_el_vencimiento_en_plataforma_conservan_la_Empresa_del_documento_en_un_Centro_compartido(bool rechazo)
    {
        var tipo = Exigido(Titular.OtraEmpresa);
        Documento(Titular.OtraEmpresa, tipo, Hoy.AddDays(-5), VigenciaDocumento.VenceEl(Hoy.AddMonths(11)));
        var canal = CanalGestionDocumental.DePlataforma(_norte.Id, "Plataforma", Guid.NewGuid(), null, null, null);
        _centros.ListaCanalesGestionDocumental.Add(canal);
        foreach (var documento in _documentos.ListaDocumentos)
        {
            var acreditacion = new AcreditacionDocumentoPlataforma(documento.Id, canal.Id);
            if (rechazo)
                acreditacion.Rechazar(CausaRechazoAcreditacion.Ilegible, "Firma ilegible", DateTime.UtcNow);
            else
                acreditacion.MarcarAceptada(VigenciaEnPlataforma.VenceEl(Hoy.AddDays(-1)));
            _documentos.ListaAcreditacionesDocumentoPlataforma.Add(acreditacion);
        }

        var (norte, sur) = await CalcularAsync();

        var bloqueos = norte.Estado.Causas.Where(c => c.Bloqueante).ToList();
        bloqueos.Should().HaveCount(2);
        foreach (var documento in _documentos.ListaDocumentos)
        {
            var causa = bloqueos.Single(c => c.DocumentoId == documento.Id);
            causa.Estado.Should().Be(rechazo ? null : EstadoDocumento.Vencido);
            (causa.OtraEmpresaId ?? _norte.EmpresaId).Should().Be(documento.EmpresaId!.Value);
            if (documento.EmpresaId == _norte.EmpresaId) causa.OtraEmpresaId.Should().BeNull();
        }
        sur.Estado.Causas.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Titular.Trabajador, -5, 0, EstadoDocumento.Vencido)]
    [InlineData(Titular.EmpresaDelCentro, -5, 10, EstadoDocumento.EnTolerancia)]
    [InlineData(Titular.OtraEmpresa, 20, 0, EstadoDocumento.Proximo)]
    public async Task Documento_360_aplica_el_plazo_y_la_tolerancia_solo_en_el_Centro_que_los_fija(
        Titular titular, int dias, int tolerancia, EstadoDocumento esperado)
    {
        var tipo = Exigido(titular, tolerancia: tolerancia);
        var emision = Hoy.AddDays(dias).AddMonths(-Plazo);
        var documento = Documento(titular, tipo, emision, VigenciaDocumento.VenceEl(Hoy.AddMonths(6)));
        var calculo = new CalculoEstadoCentroService(
            _centros, _documentos, _tipos, _trabajadores, _asignaciones, _configuracion, _empresas, _proyectos, _proyectos);
        var cabecera = new DocumentoDetalleDto(
            documento.Id, tipo.AmbitoAplicacion, "Demo", tipo.Nombre, false, emision, documento.FechaVencimiento,
            documento.EstadoVigencia, null, null, null, null, null, null, Guid.NewGuid(), default, documento.EmpresaId, documento.TrabajadorId);

        var ficha = await new ObtenerFichaDocumento360QueryHandler(
                new MediatorFalso { Respuesta = cabecera }, _documentos, _tipos, _trabajadores, _asignaciones,
                _centros, _empresas, new ProveedoresPlataformaCaeQueryContextFalso(), _configuracion, calculo, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerFichaDocumento360Query(documento.Id), CancellationToken.None);

        ficha!.Estado.Should().Be(EstadoDocumento.Vigente);
        ficha.DondeSeExige.Single(c => c.CentroId == _sur.Id).Estado.Should().Be(EstadoDocumento.Vigente);
        var norte = ficha.DondeSeExige.Single(c => c.CentroId == _norte.Id);
        norte.Estado.Should().Be(esperado);
        norte.EnToleranciaHasta.Should().Be(tolerancia > 0 ? emision.AddMonths(Plazo).AddDays(tolerancia) : null);
    }

    [Theory]
    [InlineData(Titular.Trabajador)]
    [InlineData(Titular.EmpresaDelCentro)]
    [InlineData(Titular.OtraEmpresa)]
    public async Task Lo_que_ya_vencio_en_un_Centro_lo_pone_Vencido_y_no_cuenta_en_su_porcentaje(Titular titular)
    {
        var emision = Hoy.AddMonths(-8);
        var documento = Documento(titular, Exigido(titular), emision, VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));

        var (norte, sur) = await CalcularAsync();

        norte.Estado.Estado.Should().Be(EstadoCentro.Vencido);
        var causa = norte.Estado.Causas.Should().ContainSingle(c => c.DocumentoId == documento.Id).Which;
        (causa.Estado, causa.FechaVencimiento).Should().Be((EstadoDocumento.Vencido, emision.AddMonths(Plazo)));
        norte.Cumplimiento.AlDia.Should().Be(norte.Cumplimiento.Requeridos - 1);

        sur.Estado.Estado.Should().Be(EstadoCentro.Vigente, "control: el mismo documento vale en el Centro sin plazo propio");
        sur.Cumplimiento.AlDia.Should().Be(sur.Cumplimiento.Requeridos).And.BePositive();
    }

    [Theory]
    [InlineData(Titular.Trabajador)]
    [InlineData(Titular.EmpresaDelCentro)]
    public async Task Lo_que_esta_por_vencer_en_un_Centro_avisa_en_el_y_sigue_al_dia(Titular titular)
    {
        var emision = Hoy.AddDays(20).AddMonths(-Plazo);
        Documento(titular, Exigido(titular), emision, VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));

        var (norte, sur) = await CalcularAsync();

        norte.Estado.Causas.Should().ContainSingle().Which.Estado.Should().Be(EstadoDocumento.Proximo);
        norte.Cumplimiento.AlDia.Should().Be(norte.Cumplimiento.Requeridos);
        sur.Estado.Causas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_plazo_mas_largo_que_el_documento_no_lo_alarga()
    {
        var propia = Hoy.AddDays(-3);
        Documento(Titular.Trabajador, Exigido(Titular.Trabajador, plazo: 24), Hoy.AddMonths(-8), VigenciaDocumento.VenceEl(propia));

        var (norte, _) = await CalcularAsync();

        var causa = norte.Estado.Causas.Should().ContainSingle().Which;
        (causa.Estado, causa.FechaVencimiento).Should().Be((EstadoDocumento.Vencido, propia));
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(0, 1));
    }

    [Fact]
    public async Task Un_documento_que_no_caduca_no_vence_en_ningun_Centro()
    {
        Documento(Titular.Trabajador, Exigido(Titular.Trabajador), Hoy.AddMonths(-8), VigenciaDocumento.NoCaduca);

        var (norte, _) = await CalcularAsync();

        norte.Estado.Estado.Should().Be(EstadoCentro.Vigente);
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(1, 1));
    }

    [Theory]
    [InlineData(-1, EstadoDocumento.Vencido)]
    [InlineData(20, EstadoDocumento.Proximo)]
    [InlineData(100, null)]
    public async Task Uno_sin_confirmar_avisa_por_la_fecha_del_Centro_pero_nunca_pasa_a_estar_al_dia(int diasHastaVencerAlli, EstadoDocumento? causa)
    {
        Documento(Titular.Trabajador, Exigido(Titular.Trabajador), Hoy.AddDays(diasHastaVencerAlli).AddMonths(-Plazo), VigenciaDocumento.SinConfirmar);

        var (norte, _) = await CalcularAsync();

        norte.Estado.Causas.Select(c => c.Estado).Should().Equal(causa is null ? [] : [causa]);
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(0, 1));
    }

    [Fact]
    public async Task Una_renuncia_no_se_adelanta_en_ningun_Centro()
    {
        var tipo = Exigido(Titular.Trabajador);
        tipo.EstablecerDatosAdicionales(DatosAdicionalesDocumento.Renuncia);
        Documento(Titular.Trabajador, tipo, Hoy.AddMonths(-8), VigenciaDocumento.VenceEl(Hoy.AddMonths(4)))
            .EstablecerDatosAdicionales(tipo, horas: null, nivel: null, esRenuncia: true);

        var (norte, sur) = await CalcularAsync();

        norte.Estado.Causas.Should().BeEmpty();
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(0, 1)).And.Be(sur.Cumplimiento);
    }

    [Theory]
    [InlineData(Titular.Trabajador)]
    [InlineData(Titular.EmpresaDelCentro)]
    public async Task El_plazo_de_un_Tipo_archivado_no_cuenta(Titular titular)
    {
        var tipo = Exigido(titular);
        Documento(titular, tipo, Hoy.AddMonths(-8), VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));
        tipo.Archivar(sustituto: null);

        var (norte, sur) = await CalcularAsync();

        norte.Estado.Estado.Should().Be(EstadoCentro.Vigente);
        norte.Cumplimiento.Should().Be(sur.Cumplimiento);
    }

    [Theory]
    [InlineData(-1, EstadoDocumento.Vencido, 0)]
    [InlineData(20, EstadoDocumento.Proximo, 1)]
    public async Task Lo_que_pide_un_evento_a_quien_no_tiene_Asignacion_tambien_usa_la_fecha_del_Centro(
        int diasHastaVencerAlli, EstadoDocumento estado, int alDia)
    {
        _asignaciones.ListaAsignaciones.Clear();
        var tipo = Exigido(Titular.Trabajador);
        foreach (var centro in new[] { _norte, _sur })
        {
            var evento = Proyecto.Crear(_titular.Id, centro.Id, "Evento Demo", Hoy.AddDays(-1), Hoy.AddDays(30), null, TipoProyecto.Evento);
            _proyectos.ListaProyectos.Add(evento);
            _proyectos.ListaProyectosTecnicos.Add(new ProyectoTecnico(evento.Id, _trabajador.Id, Hoy.AddDays(-1)));
            _proyectos.ListaProyectosRequisitos.Add(new ProyectoRequisito(evento.Id, tipo.Id));
        }
        var emision = Hoy.AddDays(diasHastaVencerAlli).AddMonths(-Plazo);
        Documento(Titular.Trabajador, tipo, emision, VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));

        var (norte, sur) = await CalcularAsync();

        var causa = norte.Estado.Causas.Should().ContainSingle().Which;
        (causa.Estado, causa.FechaVencimiento).Should().Be((estado, emision.AddMonths(Plazo)));
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(alDia, 1));
        sur.Estado.Causas.Should().BeEmpty();
        sur.Cumplimiento.Should().Be(new FraccionCumplimiento(1, 1));
    }

    [Fact]
    public async Task Una_copia_antigua_no_pone_Vencido_un_Centro_en_el_que_vale_el_documento_mas_reciente()
    {
        var tipo = Exigido(Titular.Trabajador);
        Documento(Titular.Trabajador, tipo, Hoy.AddMonths(-8), VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));
        Documento(Titular.Trabajador, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddMonths(11)));

        var (norte, _) = await CalcularAsync();

        norte.Estado.Estado.Should().Be(EstadoCentro.Vigente);
        norte.Cumplimiento.Should().Be(new FraccionCumplimiento(1, 1));
    }

    /// <summary>El Centro, su lista de Trabajadores y la ficha del Trabajador dicen lo mismo del mismo documento.</summary>
    [Theory]
    [InlineData(-1, false, EstadoDocumento.Vencido, true)]
    [InlineData(20, false, EstadoDocumento.Proximo, true)]
    [InlineData(100, false, EstadoDocumento.Vigente, true)]
    [InlineData(-1, true, EstadoDocumento.Vencido, true)]
    [InlineData(100, true, EstadoDocumento.SinConfirmar, false)]
    public async Task La_lista_de_Trabajadores_y_la_ficha_dicen_lo_mismo_que_el_Centro(
        int diasHastaVencerAlli, bool sinConfirmar, EstadoDocumento estado, bool conFecha)
    {
        var emision = Hoy.AddDays(diasHastaVencerAlli).AddMonths(-Plazo);
        DateOnly? propia = sinConfirmar ? null : Hoy.AddMonths(8);
        Documento(Titular.Trabajador, Exigido(Titular.Trabajador), emision, propia is { } fecha ? VigenciaDocumento.VenceEl(fecha) : VigenciaDocumento.SinConfirmar);
        DateOnly? alli = conFecha ? emision.AddMonths(Plazo) : null;

        var (norte, sur) = await CalcularAsync();

        var fila = await FilaAsync(_norte);
        var ficha = await FichaAsync(_norte);
        fila.Documentos.Select(d => (d.Estado, d.FechaVencimiento)).Should().Equal((estado, alli));
        ficha.Documentos.Select(d => (d.Estado, d.FechaVencimiento)).Should().Equal((estado, alli));
        (fila.PeorEstado, ficha.PeorEstado).Should().Be((estado, estado));
        new[] { fila.Cumplimiento, ficha.Cumplimiento, ficha.CumplimientoEnElCentro }.Should().AllBeEquivalentTo(norte.Cumplimiento);
        if (estado is EstadoDocumento.Vencido or EstadoDocumento.Proximo)
            norte.Estado.Causas.Should().ContainSingle().Which.Should().Match<CausaEstadoCentro>(c => c.Estado == estado && c.FechaVencimiento == alli);

        (await FilaAsync(_sur)).Documentos.Should().ContainSingle().Which.FechaVencimiento.Should().Be(propia, "control: sin plazo, la del documento");
        (await FichaAsync(_sur)).Cumplimiento.Should().Be(sur.Cumplimiento);
    }

    [Fact]
    public async Task La_tolerancia_del_Centro_se_cuenta_desde_la_fecha_que_vale_en_el()
    {
        var tipo = Exigido(Titular.Trabajador, tolerancia: 10);
        var emision = Hoy.AddDays(-3).AddMonths(-Plazo);
        Documento(Titular.Trabajador, tipo, emision, VigenciaDocumento.VenceEl(Hoy.AddMonths(8)));

        var (norte, _) = await CalcularAsync();

        var hasta = emision.AddMonths(Plazo).AddDays(10);
        foreach (var documentos in new[] { (await FilaAsync(_norte)).Documentos, (await FichaAsync(_norte)).Documentos })
            documentos.Select(d => (d.Estado, d.EnToleranciaHasta)).Should().Equal((EstadoDocumento.EnTolerancia, hasta));
        (await FilaAsync(_norte)).Cumplimiento.Should().Be(norte.Cumplimiento).And.Be(new FraccionCumplimiento(0, 1));
    }

    [Fact]
    public async Task Lo_que_vence_en_el_Centro_durante_la_Visita_se_marca_aunque_el_documento_dure_mas()
    {
        Documento(Titular.Trabajador, Exigido(Titular.Trabajador), Hoy.AddDays(60).AddMonths(-Plazo), VigenciaDocumento.VenceEl(Hoy.AddMonths(8)));

        (await FilaAsync(_norte, finDeLaVisita: Hoy.AddDays(70))).Documentos.Should().ContainSingle().Which.CaducaEnVentanaVisita.Should().BeTrue();
        (await FilaAsync(_sur, finDeLaVisita: Hoy.AddDays(70))).Documentos.Should().ContainSingle().Which.CaducaEnVentanaVisita.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_plazo_no_cuenta_en_la_lista_ni_en_la_ficha_si_no_cuenta_en_el_Centro(bool archivado)
    {
        var tipo = Exigido(Titular.Trabajador);
        Documento(Titular.Trabajador, tipo, Hoy.AddMonths(-8), VigenciaDocumento.VenceEl(Hoy.AddMonths(4)));
        // Archivado, o con una renovación: el plazo del Centro no pone Vencida la copia antigua.
        if (archivado) tipo.Archivar(sustituto: null);
        else Documento(Titular.Trabajador, tipo, Hoy.AddMonths(-1), VigenciaDocumento.VenceEl(Hoy.AddMonths(11)));

        var (norte, _) = await CalcularAsync();

        norte.Estado.Estado.Should().Be(EstadoCentro.Vigente);
        var (fila, ficha) = (await FilaAsync(_norte), await FichaAsync(_norte));
        (fila.PeorEstado, ficha.PeorEstado).Should().Be((EstadoDocumento.Vigente, EstadoDocumento.Vigente));
        fila.Cumplimiento.Should().Be(norte.Cumplimiento).And.Be(ficha.Cumplimiento);
    }

    private async Task<TrabajadorAsignacionDocumentacionDto> FilaAsync(Centro centro, DateOnly? finDeLaVisita = null) =>
        (await new ObtenerAsignacionesDocumentacionPorCentroQueryHandler(
                _asignaciones, _trabajadores, _tipos, _documentos, _configuracion, _centros, new AlcanceDatosServiceFalso(), new SituacionDocumentosSinDatos())
            .Handle(new ObtenerAsignacionesDocumentacionPorCentroQuery(centro.Id, finDeLaVisita), CancellationToken.None))
        .Should().ContainSingle().Subject;

    private async Task<CentroDocumentacionTrabajadorDto> FichaAsync(Centro centro) =>
        (await new ObtenerDocumentacionPorCentroDeTrabajadorQueryHandler(
                _asignaciones, _centros, _empresas, _tipos, _documentos, _configuracion, _trabajadores, new AlcanceDatosServiceFalso(), new SituacionDocumentosSinDatos())
            .Handle(new ObtenerDocumentacionPorCentroDeTrabajadorQuery(_trabajador.Id), CancellationToken.None))
        .Single(c => c.CentroId == centro.Id);

    private async Task<((ResultadoEstadoCentro Estado, FraccionCumplimiento Cumplimiento) Norte, (ResultadoEstadoCentro Estado, FraccionCumplimiento Cumplimiento) Sur)> CalcularAsync()
    {
        var calculo = new CalculoEstadoCentroService(
            _centros, _documentos, _tipos, _trabajadores, _asignaciones, _configuracion, _empresas, _proyectos, _proyectos);
        var estados = await calculo.CalcularAsync([_norte.Id, _sur.Id], CancellationToken.None);
        var cumplimientos = await calculo.CalcularCumplimientoAsync([_norte.Id, _sur.Id], CancellationToken.None);
        return ((estados[_norte.Id], cumplimientos[_norte.Id]), (estados[_sur.Id], cumplimientos[_sur.Id]));
    }

    private Trabajador Asignado(Empresa empresa)
    {
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Demo", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        foreach (var centro in new[] { _norte, _sur })
            _asignaciones.ListaAsignaciones.Add(new Asignacion(trabajador.Id, centro.Id, Hoy.AddDays(-10)));
        return trabajador;
    }

    private TipoDocumento Exigido(Titular titular, int plazo = Plazo, int? tolerancia = null)
    {
        var tipo = new TipoDocumento(
            "Requisito Demo", vigenciaMeses: 12, aplicaVencimientoAutomatico: false, orden: 1,
            titular == Titular.Trabajador ? AmbitoAplicacion.Trabajador : AmbitoAplicacion.Empresa, RequisitoDocumental.No);
        _tipos.ListaTiposDocumento.Add(tipo);
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, _norte.Id, incluido: true, periodicidadEspecialMeses: plazo, toleranciaDias: tolerancia));
        _tipos.ListaTiposDocumentoCentros.Add(new TipoDocumentoCentro(tipo.Id, _sur.Id, incluido: true));
        return tipo;
    }

    private Documento Documento(Titular titular, TipoDocumento tipo, DateOnly emision, VigenciaDocumento vigencia)
    {
        if (titular == Titular.OtraEmpresa)
        {
            Asignado(_otra);
            // La Empresa del Centro lo tiene en regla: la causa solo puede venir de la otra.
            _documentos.ListaDocumentos.Add(CaeManager.Domain.Documentos.Documento.DeEmpresa(
                _proveedora.Id, tipo.Id, Hoy.AddDays(-5), VigenciaDocumento.VenceEl(Hoy.AddMonths(11))));
        }

        var documento = titular switch
        {
            Titular.Trabajador => CaeManager.Domain.Documentos.Documento.DeTrabajador(_trabajador.Id, tipo.Id, emision, vigencia),
            Titular.EmpresaDelCentro => CaeManager.Domain.Documentos.Documento.DeEmpresa(_proveedora.Id, tipo.Id, emision, vigencia),
            _ => CaeManager.Domain.Documentos.Documento.DeEmpresa(_otra.Id, tipo.Id, emision, vigencia)
        };
        _documentos.ListaDocumentos.Add(documento);
        return documento;
    }
}
