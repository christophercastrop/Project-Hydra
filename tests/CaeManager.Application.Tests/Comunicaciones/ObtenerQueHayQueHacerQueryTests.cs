using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// GD-21. Las reglas se prueban con las consultas de origen sustituidas; la visibilidad, con los handlers reales de la
/// conversación y del listado de Gestiones.
/// </summary>
public class ObtenerQueHayQueHacerQueryTests
{
    private static readonly DateOnly Hoy = DiaDeNegocio.Hoy();
    private static readonly DateTime Ayer = DateTime.UtcNow.AddDays(-1);

    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly Emisor _emisor = new();

    private Task<IReadOnlyList<TareaPorHacerDto>?> Consultar(Guid? conversacionId = null, Guid? gestionId = null) =>
        new ObtenerQueHayQueHacerQueryHandler(_emisor, _comunicaciones)
            .Handle(new ObtenerQueHayQueHacerQuery(conversacionId, gestionId), CancellationToken.None);

    private async Task<IReadOnlyList<TareaPorHacerDto>> DelHilo(ConversacionDetalleDto hilo)
    {
        _emisor.Hilo = hilo;
        return (await Consultar(hilo.Id))!;
    }

    private static MensajeDetalleDto Mensaje(
        DireccionMensaje direccion, int minutos = 0, EstadoEntregaMensaje? entrega = null, bool automatico = false,
        MotivoRuidoMensaje ruido = MotivoRuidoMensaje.Ninguno, SugerenciaVisitaDetalleDto? visita = null,
        IReadOnlyList<SugerenciaGestionDetalleDto>? gestiones = null, bool soloRepeticiones = false) =>
        new(Guid.NewGuid(), direccion, CanalConversacion.Correo, "contratista@ejemplo.test", "", Ayer.AddMinutes(minutos), [],
            visita, gestiones ?? [], entrega, null, ruido, false, soloRepeticiones, automatico);

    private static ConversacionDetalleDto Hilo(
        IReadOnlyList<MensajeDetalleDto> mensajes, EstadoConversacion estado = EstadoConversacion.Abierta,
        IReadOnlyList<VisitaDelHiloDto>? visitas = null) =>
        new(Guid.NewGuid(), null, null, "Acceso", estado, null, null, Ayer, mensajes, [], [], [], Visitas: visitas);

    private static VisitaDelHiloDto Visita(Guid centroId, int enDias = 3) =>
        new(Guid.NewGuid(), "Nave Norte", Hoy.AddDays(enDias), Hoy.AddDays(enDias), centroId);

    private static DocumentoVisitaItemDto Documento(Guid tipoId, CoberturaDeVisita cobertura, Guid? trabajadorId) =>
        new(null, trabajadorId, tipoId, "Aptitud médica", EstadoDocumento.Faltante, null, null, cobertura);

    private static DocumentacionVisitaDto Documentacion(Guid trabajadorId, params (Guid Tipo, CoberturaDeVisita Cobertura)[] documentos) =>
        new(Guid.NewGuid(), new SeccionDocumentacionDto(EstadoDocumento.Vigente, []),
            [new TrabajadorDocumentacionDto(trabajadorId, "Ana García", "Demo SL", new SeccionDocumentacionDto(
                EstadoDocumento.Faltante, documentos.Select(d => Documento(d.Tipo, d.Cobertura, trabajadorId)).ToList()))]);

    private static CanalGestionResumenDto CanalCorreo() => new(
        Guid.NewGuid(), TipoCanalGestion.Email, "Acceso", true, null, null, null, "acceso@ejemplo.test", "Marta",
        null, false, Guid.NewGuid());

    [Fact]
    public async Task Un_correo_sin_contestar_es_una_tarea_y_se_cierra_al_enviar_la_respuesta()
    {
        var entrante = Mensaje(DireccionMensaje.Entrante);

        var antes = await DelHilo(Hilo([entrante]));
        var fallido = await DelHilo(Hilo([entrante, Mensaje(DireccionMensaje.Saliente, 5, EstadoEntregaMensaje.Fallido)]));
        var despues = await DelHilo(Hilo([entrante, Mensaje(DireccionMensaje.Saliente, 5)]));

        var tarea = antes.Should().ContainSingle().Subject;
        tarea.Tipo.Should().Be(TipoTareaPorHacer.ContestarMensaje);
        tarea.Fuente.Id.Should().Be(entrante.Id);
        tarea.Fuente.Detalle.Should().Be("contratista@ejemplo.test");
        fallido.Should().ContainSingle(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje, "lo que no salió no contesta");
        despues.Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoConversacion.EsperandoRespuestaExterna)]
    [InlineData(EstadoConversacion.EnEsperaDeTercero)]
    [InlineData(EstadoConversacion.Resuelta)]
    [InlineData(EstadoConversacion.Cerrada)]
    public async Task No_toca_contestar_si_el_hilo_espera_a_otros_o_esta_terminado(EstadoConversacion estado) =>
        (await DelHilo(Hilo([Mensaje(DireccionMensaje.Entrante)], estado))).Should().BeEmpty();

    [Fact]
    public async Task Un_correo_marcado_como_ruido_o_un_acuse_no_piden_contestacion() =>
        (await DelHilo(Hilo([
            Mensaje(DireccionMensaje.Entrante, ruido: MotivoRuidoMensaje.PosiblePhishing),
            Mensaje(DireccionMensaje.Entrante, 1, automatico: true)]))).Should().BeEmpty();

    [Fact]
    public async Task La_documentacion_de_la_Visita_da_una_tarea_por_requisito_y_desaparece_al_quedar_cubierto()
    {
        var (centroId, trabajadorId) = (Guid.NewGuid(), Guid.NewGuid());
        var (falta, vence, sinConfirmar) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var primera = Visita(centroId, 2);
        var segunda = Visita(centroId, 9);
        var hilo = Hilo([], visitas: [segunda, primera, Visita(centroId, -5)]);
        _emisor.Documentacion = _ => Documentacion(trabajadorId,
            (falta, CoberturaDeVisita.Falta), (vence, CoberturaDeVisita.VenceAntes),
            (sinConfirmar, CoberturaDeVisita.SinConfirmar), (Guid.NewGuid(), CoberturaDeVisita.Cubierto));
        _emisor.Canales = [CanalCorreo()];

        var tareas = await DelHilo(hilo);

        tareas.Select(t => (t.Tipo, t.TipoDocumentoId)).Should().Equal(
            (TipoTareaPorHacer.PedirDocumento, falta),
            (TipoTareaPorHacer.RenovarDocumento, vence),
            (TipoTareaPorHacer.ConfirmarVigencia, sinConfirmar));
        tareas.Should().OnlyContain(t => t.Fuente.Id == primera.Id && t.TrabajadorNombre == "Ana García"
            && t.Acceso!.Destino == "acceso@ejemplo.test" && t.Acceso.Contacto == "Marta");
        _emisor.VisitasConsultadas.Should().Equal(primera.Id, segunda.Id);

        _emisor.Documentacion = _ => Documentacion(trabajadorId, (falta, CoberturaDeVisita.Cubierto));
        (await DelHilo(hilo)).Should().BeEmpty();
    }

    [Fact]
    public async Task Si_no_consta_como_se_entra_ni_quien_entra_la_tarea_es_averiguarlo()
    {
        _emisor.Documentacion = _ => new DocumentacionVisitaDto(
            Guid.NewGuid(), new SeccionDocumentacionDto(EstadoDocumento.Vigente, []), []);

        var tareas = await DelHilo(Hilo([], visitas: [Visita(Guid.NewGuid())]));

        tareas.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.AveriguarAccesoAlCentro, TipoTareaPorHacer.AveriguarQuienEntra);
    }

    [Fact]
    public async Task Un_Centro_sin_gestion_CAE_no_genera_tareas_y_una_documentacion_no_calculable_no_se_calla()
    {
        var hilo = Hilo([], visitas: [Visita(Guid.NewGuid())]);
        _emisor.Documentacion = _ => new DocumentacionVisitaDto(
            Guid.NewGuid(), new SeccionDocumentacionDto(EstadoDocumento.Vigente, []), [], RequiereGestionCae: false);
        (await DelHilo(hilo)).Should().BeEmpty();

        _emisor.Documentacion = _ => null;
        (await DelHilo(hilo)).Should().ContainSingle(t => t.Tipo == TipoTareaPorHacer.ComprobarDocumentacion);
    }

    [Fact]
    public async Task Las_propuestas_pendientes_se_revisan_y_si_les_faltan_datos_se_averiguan()
    {
        var completa = new SugerenciaVisitaDetalleDto(Guid.NewGuid(), Guid.NewGuid(), "Nave Norte", Hoy, Hoy, "", 90, 90, 90);
        var sinCentro = completa with { CentroId = null, CentroNombre = null };
        var item = new SugerenciaGestionDetalleDto(
            Guid.NewGuid(), Guid.NewGuid(), "Ana García", Guid.NewGuid(), "Aptitud médica", "", 90, 90, 90);

        var tareas = await DelHilo(Hilo([
            Mensaje(DireccionMensaje.Entrante, visita: completa, gestiones: [item]),
            Mensaje(DireccionMensaje.Entrante, 1, visita: sinCentro, gestiones: [item with { Id = Guid.NewGuid() }]),
            Mensaje(DireccionMensaje.Entrante, 2, gestiones: [item with { TrabajadorId = Guid.NewGuid() }], soloRepeticiones: true)],
            EstadoConversacion.Resuelta));

        tareas.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.RevisarVisitaPropuesta, TipoTareaPorHacer.AveriguarDatosDeVisitaPropuesta,
            TipoTareaPorHacer.RevisarGestionPropuesta);
    }

    [Theory]
    [InlineData(IntencionCae.CoordinacionAcceso, ConfianzaIntencion.Alta, false, true)]
    [InlineData(IntencionCae.UrgenciaAcceso, ConfianzaIntencion.Baja, true, true)]
    [InlineData(IntencionCae.CoordinacionAcceso, ConfianzaIntencion.Media, false, false)]
    [InlineData(IntencionCae.DocumentacionMensual, ConfianzaIntencion.Alta, true, false)]
    public async Task Pedir_entrar_sin_Visita_anotada_es_una_tarea_solo_con_intencion_fiable(
        IntencionCae intencion, ConfianzaIntencion confianza, bool confirmada, bool sale)
    {
        _emisor.Intencion = new IntencionConversacionDto(intencion, intencion, confianza, confirmada, null, null);

        var tareas = await DelHilo(Hilo([Mensaje(DireccionMensaje.Entrante)]));

        tareas.Any(t => t.Tipo == TipoTareaPorHacer.AnotarVisitaPedida).Should().Be(sale);
    }

    [Fact]
    public async Task Fuera_de_cartera_no_hay_lista_de_la_conversacion()
    {
        var suya = Guid.NewGuid();
        var (conversacion, _) = SembrarConversacion(empresaId: suya);
        _emisor.DetalleReal = DetalleReal(empresaIdsParaGestion: [Guid.NewGuid()]);

        (await Consultar(conversacion.Id)).Should().BeNull();
        _emisor.Enviadas.Should().ContainSingle("sin acceso al hilo no se consulta nada más");

        _emisor.DetalleReal = DetalleReal(empresaIdsParaGestion: [suya]);
        (await Consultar(conversacion.Id)).Should().ContainSingle(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje);
    }

    [Fact]
    public async Task Una_Gestion_de_un_Centro_fuera_de_cartera_no_da_lista()
    {
        var gestiones = new MundoGestiones(mensajeOrigenId: null);
        _emisor.GestionesReales = gestiones.Handler(centroIdsVisibles: [Guid.NewGuid()]);

        (await Consultar(gestionId: gestiones.Gestion.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Una_Gestion_cuya_conversacion_no_se_puede_abrir_solo_enseña_la_Gestion()
    {
        var (_, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var gestiones = new MundoGestiones(mensaje.Id);
        _emisor.GestionesReales = gestiones.Handler(centroIdsVisibles: [gestiones.Centro.Id]);
        _emisor.DetalleReal = DetalleReal(empresaIdsParaGestion: [Guid.NewGuid()]);

        var tareas = await Consultar(gestionId: gestiones.Gestion.Id);

        tareas!.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.AveriguarAccesoAlCentro, TipoTareaPorHacer.CompletarGestion);
        tareas.Should().OnlyContain(t => t.Fuente.Origen == OrigenTareaPorHacer.Gestion);

        gestiones.Gestion.Completar(DateTime.UtcNow);
        (await Consultar(gestionId: gestiones.Gestion.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Desde_Gestiones_sale_la_misma_lista_que_desde_la_conversacion()
    {
        var entrante = Mensaje(DireccionMensaje.Entrante);
        var hilo = Hilo([entrante]);
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var gestiones = new MundoGestiones(mensaje.Id);
        _emisor.GestionesReales = gestiones.Handler(centroIdsVisibles: null);
        _emisor.Hilo = hilo with { Id = conversacion.Id, Mensajes = [entrante with { Id = mensaje.Id }] };

        var desdeHilo = await Consultar(conversacion.Id);
        var desdeGestion = await Consultar(gestionId: gestiones.Gestion.Id);

        desdeGestion.Should().BeEquivalentTo(desdeHilo, o => o.WithStrictOrdering());
        desdeGestion!.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.ContestarMensaje, TipoTareaPorHacer.AveriguarAccesoAlCentro, TipoTareaPorHacer.CompletarGestion);
    }

    private (Conversacion, Mensaje) SembrarConversacion(Guid empresaId)
    {
        var conversacion = new Conversacion("Acceso", empresaId: empresaId);
        var mensaje = new Mensaje(
            conversacion.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "contratista@ejemplo.test", "<p>Hola</p>", Ayer);
        _comunicaciones.ListaConversaciones.Add(conversacion);
        _comunicaciones.ListaMensajes.Add(mensaje);
        return (conversacion, mensaje);
    }

    private ObtenerConversacionPorIdQueryHandler DetalleReal(IReadOnlyList<Guid> empresaIdsParaGestion)
    {
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [], centroIdsVisibles: [], empresaIdsParaGestion: empresaIdsParaGestion);
        return new ObtenerConversacionPorIdQueryHandler(
            new CentrosQueryContextFalso(), _comunicaciones, new TrabajadoresQueryContextFalso(),
            new TiposDocumentoQueryContextFalso(), new SinVisitas(),
            CaeManager.Application.DependencyInjection.ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(
                new DocumentosQueryContextFalso(), new Proyectos.ProyectosQueryContextFalso(), alcance),
            new EmpresasQueryContextFalso(), new Reclamaciones.ReclamacionesQueryContextFalso(), alcance,
            new SanitizadorIdentidad(), null!, Common.PoliticaNotaInternaPruebas.Con("GestorCae"));
    }

    private sealed class MundoGestiones
    {
        private readonly Trabajador _trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "García", "77189989B");
        private readonly TipoDocumento _tipo = new("Aptitud médica", vigenciaMeses: null, aplicaVencimientoAutomatico: false,
            orden: 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);

        public Centro Centro { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Nave Norte");
        public Gestion Gestion { get; }

        public MundoGestiones(Guid? mensajeOrigenId) =>
            Gestion = new Gestion(_trabajador.Id, Centro.Id, _tipo.Id, mensajeOrigenId);

        public ObtenerGestionesQueryHandler Handler(IReadOnlyList<Guid>? centroIdsVisibles) => new(
            new GestionesEnMemoria([Gestion]),
            new TrabajadoresQueryContextFalso { ListaTrabajadores = { _trabajador } },
            new CentrosQueryContextFalso { ListaCentros = { Centro } },
            new TiposDocumentoQueryContextFalso { ListaTiposDocumento = { _tipo } },
            new AlcanceDatosServiceFalso(tieneAccesoTotal: centroIdsVisibles is null, centroIdsVisibles: centroIdsVisibles));
    }

    private sealed class GestionesEnMemoria(IReadOnlyList<Gestion> gestiones) : IGestionesQueryContext
    {
        public IQueryable<Gestion> Gestiones => new Integraciones.TestAsyncQueryable<Gestion>(gestiones.AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }

    private sealed class SinVisitas : CaeManager.Application.Visitas.IVisitasQueryContext
    {
        public IQueryable<Domain.Visitas.Visita> Visitas =>
            new Integraciones.TestAsyncQueryable<Domain.Visitas.Visita>(Array.Empty<Domain.Visitas.Visita>().AsQueryable());
        public IQueryable<Domain.Visitas.VisitaTrabajador> VisitasTrabajadores => throw new NotSupportedException();
    }

    private sealed class SanitizadorIdentidad : ISanitizadorHtmlService
    {
        public string Sanear(string? html) => html ?? string.Empty;
    }

    /// <summary>Sustituye las consultas de origen; con un handler real puesto, decide él.</summary>
    private sealed class Emisor : ISender
    {
        public ConversacionDetalleDto? Hilo { get; set; }
        public ObtenerConversacionPorIdQueryHandler? DetalleReal { get; set; }
        public ObtenerGestionesQueryHandler? GestionesReales { get; set; }
        public Func<Guid, DocumentacionVisitaDto?> Documentacion { get; set; } = _ => null;
        public IReadOnlyList<CanalGestionResumenDto> Canales { get; set; } = [];
        public IntencionConversacionDto? Intencion { get; set; }
        public List<object> Enviadas { get; } = [];
        public List<Guid> VisitasConsultadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviadas.Add(request);
            object? respuesta = request switch
            {
                ObtenerConversacionPorIdQuery q => DetalleReal is null ? Hilo : await DetalleReal.Handle(q, cancellationToken),
                ObtenerGestionesQuery q => GestionesReales is null
                    ? new ResultadoPaginado<GestionListaDto>([], 0, 1, q.TamanoPagina)
                    : await GestionesReales.Handle(q, cancellationToken),
                ObtenerDocumentacionVisitaQuery q => Consultada(q.VisitaId),
                ObtenerCanalesGestionDeCentroQuery => Canales,
                ObtenerIntencionConversacionQuery => Intencion,
                _ => throw new NotSupportedException(request.GetType().Name)
            };
            return (TResponse)respuesta!;
        }

        private DocumentacionVisitaDto? Consultada(Guid visitaId)
        {
            VisitasConsultadas.Add(visitaId);
            return Documentacion(visitaId);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
