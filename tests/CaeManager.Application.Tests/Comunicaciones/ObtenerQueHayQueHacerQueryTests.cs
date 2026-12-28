using CaeManager.Application.Centros.Queries.ObtenerCanalesGestionDeCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.Comunicaciones.Queries.ObtenerIntencionConversacion;
using CaeManager.Application.Comunicaciones.Queries.ObtenerQueHayQueHacer;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Gestiones.Queries.ObtenerGestiones;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Comercial.LineaOutbound;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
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
    private readonly Emisor _emisor;
    private readonly GestionesEnMemoria _gestiones = new();
    private readonly Invalidador _invalidador;
    private readonly SesionDePrueba _sesion;

    public ObtenerQueHayQueHacerQueryTests()
    {
        _emisor = new Emisor(_comunicaciones);
        _invalidador = new Invalidador(_comunicaciones);
        _sesion = new SesionDePrueba(_comunicaciones);
    }

    private Task<IReadOnlyList<TareaPorHacerDto>?> Consultar(Guid? conversacionId = null, Guid? gestionId = null) =>
        new ObtenerQueHayQueHacerQueryHandler(
                _emisor, _comunicaciones, _gestiones, new TenantFijo(), new SoloInboundFijo(false),
                new LecturaConVisibilidad(_comunicaciones, _invalidador, [], _sesion, _sesion, MemoriasDePrueba.Crear()))
            .Handle(new ObtenerQueHayQueHacerQuery(conversacionId, gestionId), CancellationToken.None);

    private async Task<IReadOnlyList<TareaPorHacerDto>> DelHilo(ConversacionDetalleDto hilo)
    {
        _emisor.Hilo = hilo;
        return (await Consultar(hilo.Id))!;
    }

    private static MensajeDetalleDto Mensaje(
        DireccionMensaje direccion, int minutos = 0, EstadoEntregaMensaje? entrega = null, bool automatico = false,
        MotivoRuidoMensaje ruido = MotivoRuidoMensaje.Ninguno, SugerenciaVisitaDetalleDto? visita = null,
        IReadOnlyList<SugerenciaGestionDetalleDto>? gestiones = null, bool soloRepeticiones = false, bool ruidoConfirmado = false) =>
        new(Guid.NewGuid(), direccion, CanalConversacion.Correo, "contratista@ejemplo.test", "", Ayer.AddMinutes(minutos), [],
            visita, gestiones ?? [], entrega, null, ruido, ruidoConfirmado, soloRepeticiones, automatico);

    private static ConversacionDetalleDto Hilo(
        IReadOnlyList<MensajeDetalleDto> mensajes, EstadoConversacion estado = EstadoConversacion.Abierta,
        IReadOnlyList<VisitaDelHiloDto>? visitas = null) =>
        new(Guid.NewGuid(), null, null, "Acceso", estado, null, null, Ayer, mensajes, [], [], [], Guid.NewGuid(), Visitas: visitas);

    private static VisitaDelHiloDto Visita(Guid centroId, int enDias = 3) =>
        new(Guid.NewGuid(), "Nave Norte", Hoy.AddDays(enDias), Hoy.AddDays(enDias), centroId);

    private static readonly DateOnly VenceEnElCentro = Hoy.AddDays(1);

    private static DocumentoVisitaItemDto Documento(Guid tipoId, CoberturaDeVisita cobertura, Guid? trabajadorId) =>
        new(null, trabajadorId, tipoId, "Aptitud médica", EstadoDocumento.Faltante, Hoy.AddDays(125), null, cobertura,
            cobertura == CoberturaDeVisita.VenceAntes ? VenceEnElCentro : null);

    private static DocumentacionVisitaDto Documentacion(Guid trabajadorId, params (Guid Tipo, CoberturaDeVisita Cobertura)[] documentos) =>
        new(Guid.NewGuid(), new SeccionDocumentacionDto(EstadoDocumento.Vigente, []),
            [new TrabajadorDocumentacionDto(trabajadorId, "Ana García", "Demo SL", new SeccionDocumentacionDto(
                EstadoDocumento.Faltante, documentos.Select(d => Documento(d.Tipo, d.Cobertura, trabajadorId)).ToList()))]);

    private static CanalGestionResumenDto CanalCorreo() => new(
        Guid.NewGuid(), TipoCanalGestion.Email, "Acceso", true, null, null, null, "acceso@ejemplo.test", "Marta",
        null, false, Guid.NewGuid());

    private static CanalGestionResumenDto CanalPlataforma(string? plataforma, bool principal) => new(
        Guid.NewGuid(), TipoCanalGestion.Plataforma, "Gestión general", principal, Guid.NewGuid(), plataforma, null, null, null,
        null, false, Guid.NewGuid());

    [Fact]
    public async Task Un_correo_sin_contestar_es_una_tarea_y_se_cierra_al_enviar_la_respuesta()
    {
        var entrante = Mensaje(DireccionMensaje.Entrante);

        var hilo = Hilo([entrante]);
        var antes = await DelHilo(hilo);
        var fallido = await DelHilo(Hilo([entrante, Mensaje(DireccionMensaje.Saliente, 5, EstadoEntregaMensaje.Fallido)]));
        var despues = await DelHilo(Hilo([entrante, Mensaje(DireccionMensaje.Saliente, 5)]));

        var tarea = antes.Should().ContainSingle().Subject;
        tarea.Tipo.Should().Be(TipoTareaPorHacer.ContestarMensaje);
        tarea.Fuente.Id.Should().Be(entrante.Id);
        tarea.Fuente.ConversacionId.Should().Be(hilo.Id);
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
        tareas.Should().OnlyContain(t => t.Fuente.ConversacionId == null, "una tarea de Visita abre la Visita");
        tareas.Should().OnlyContain(t => t.Fuente.Id == primera.Id && t.TrabajadorNombre == "Ana García"
            && t.Acceso!.Destino == "acceso@ejemplo.test" && t.Acceso.Contacto == "Marta");
        tareas.Select(t => t.Fecha).Should().Equal([null, VenceEnElCentro, null],
            "solo la renovación lleva fecha, y es la del Centro, no la general del Documento");
        _emisor.VisitasConsultadas.Should().Equal(primera.Id, segunda.Id);

        _emisor.Documentacion = _ => Documentacion(trabajadorId, (falta, CoberturaDeVisita.Cubierto));
        (await DelHilo(hilo)).Should().BeEmpty();
    }

    [Fact]
    public async Task El_mismo_requisito_no_se_funde_si_cambia_el_Centro_o_lo_que_hay_que_hacer()
    {
        var (centroA, centroB, trabajadorId, tipo) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (primera, segunda, tercera) = (Visita(centroA, 2), Visita(centroB, 4), Visita(centroA, 6));
        _emisor.Documentacion = id => Documentacion(trabajadorId,
            (tipo, id == primera.Id ? CoberturaDeVisita.SinConfirmar : CoberturaDeVisita.VenceAntes));
        _emisor.Canales = [CanalCorreo()];

        var tareas = await DelHilo(Hilo([], visitas: [primera, segunda, tercera]));

        tareas.Select(t => (t.Tipo, t.CentroId, t.Fuente.Id)).Should().Equal(
            (TipoTareaPorHacer.ConfirmarVigencia, centroA, primera.Id),
            (TipoTareaPorHacer.RenovarDocumento, centroB, segunda.Id),
            (TipoTareaPorHacer.RenovarDocumento, centroA, tercera.Id));

        _emisor.Documentacion = _ => Documentacion(trabajadorId, (tipo, CoberturaDeVisita.VenceAntes));
        (await DelHilo(Hilo([], visitas: [primera, segunda, tercera]))).Select(t => t.CentroId).Should().Equal(
            [centroA, centroB], "en el mismo Centro y con la misma acción sí es una sola tarea");
    }

    [Theory]
    [InlineData(MotivoRuidoMensaje.PosiblePhishing, false, false, false)]
    [InlineData(MotivoRuidoMensaje.PosiblePhishing, false, true, true)]
    [InlineData(MotivoRuidoMensaje.Ninguno, true, false, false)]
    [InlineData(MotivoRuidoMensaje.Ninguno, true, true, true)]
    public async Task Contestar_usa_el_ruido_efectivo_de_Comunicaciones(
        MotivoRuidoMensaje motivo, bool soloRepeticiones, bool confirmadoImportante, bool sale)
    {
        var tareas = await DelHilo(Hilo([Mensaje(DireccionMensaje.Entrante, ruido: motivo,
            soloRepeticiones: soloRepeticiones, ruidoConfirmado: confirmadoImportante)]));

        tareas.Any(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje).Should().Be(sale);
    }

    [Fact]
    public async Task Las_propuestas_con_Trabajador_o_Tipo_sin_identificar_no_se_funden()
    {
        var (trabajador, tipo) = (Guid.NewGuid(), Guid.NewGuid());
        SugerenciaGestionDetalleDto Item(Guid? trabajadorId, Guid? tipoId) =>
            new(Guid.NewGuid(), trabajadorId, null, tipoId, null, "", 90, 90, 90);

        var tareas = await DelHilo(Hilo([
            Mensaje(DireccionMensaje.Entrante, gestiones: [Item(null, tipo), Item(trabajador, null), Item(trabajador, tipo)]),
            Mensaje(DireccionMensaje.Entrante, 1, gestiones: [Item(null, tipo), Item(trabajador, null), Item(trabajador, tipo)])],
            EstadoConversacion.Resuelta));

        tareas.Select(t => (t.TrabajadorId, t.TipoDocumentoId)).Should().Equal(
            (null, tipo), (trabajador, null), (trabajador, tipo), (null, tipo), (trabajador, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ResolucionSugerencia.Confirmada)]
    [InlineData(ResolucionSugerencia.Descartada)]
    public async Task Con_una_propuesta_de_Visita_que_el_hilo_no_enseña_no_se_pide_anotarla(ResolucionSugerencia? resolucion)
    {
        // Sin SugerenciaVisita en el detalle: es lo que se ve de una resuelta o de un Centro fuera de cartera.
        var entrante = Mensaje(DireccionMensaje.Entrante);
        _emisor.Intencion = IntencionDeEntrar();
        var sugerencia = new SugerenciaVisitaCorreo(entrante.Id, Guid.NewGuid(), Hoy, Hoy, "Piden entrar", 90, 90, 90);
        if (resolucion is { } r) sugerencia.Resolver(r);
        _comunicaciones.ListaSugerenciasVisitaCorreo.Add(sugerencia);

        var tareas = await DelHilo(Hilo([entrante]));

        tareas.Select(t => t.Tipo).Should().Equal(TipoTareaPorHacer.ContestarMensaje);
    }

    [Fact]
    public async Task La_propuesta_de_otro_hilo_no_cuenta_y_la_Visita_creada_si()
    {
        var entrante = Mensaje(DireccionMensaje.Entrante);
        _emisor.Intencion = IntencionDeEntrar();
        _comunicaciones.ListaSugerenciasVisitaCorreo.Add(
            new SugerenciaVisitaCorreo(Guid.NewGuid(), null, Hoy, Hoy, "", 90, 90, 90));
        var hilo = Hilo([entrante]);

        (await DelHilo(hilo)).Should().Contain(t => t.Tipo == TipoTareaPorHacer.AnotarVisitaPedida);

        var conVisita = hilo with
        {
            Eventos = [new EventoDetalleDto(Guid.NewGuid(), TipoEventoConversacion.VisitaCreada, null, Ayer, "")]
        };
        (await DelHilo(conVisita)).Should().NotContain(t => t.Tipo == TipoTareaPorHacer.AnotarVisitaPedida);
    }

    private static IntencionConversacionDto IntencionDeEntrar() => new(
        IntencionCae.CoordinacionAcceso, IntencionCae.CoordinacionAcceso, ConfianzaIntencion.Alta, false, null, null);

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
            Mensaje(DireccionMensaje.Entrante, 2,
                gestiones: [item with { TrabajadorId = Guid.NewGuid(), EsRepeticionSinConfirmar = true }], soloRepeticiones: true)],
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
        var mundo = new MundoGestiones(_gestiones);
        var gestion = mundo.Crear();
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: [Guid.NewGuid()]);

        (await Consultar(gestionId: gestion.Id)).Should().BeNull();

        // Competidora visible: preguntar por la de fuera de cartera no puede apoyarse en que se vea otra. Sus entidades
        // existen, así que solo la cartera de Centros la puede excluir.
        var deOtroCentro = mundo.CrearDeOtroCentro();
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        (await Consultar(gestionId: deOtroCentro.Id)).Should().NotBeNull("control: con acceso a los dos Centros, se abre");
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: [mundo.Centro.Id]);

        (await Consultar(gestionId: gestion.Id)).Should().NotBeNull("control: esta sí está en cartera");
        (await Consultar(gestionId: deOtroCentro.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Una_Gestion_cuya_conversacion_no_se_puede_abrir_solo_enseña_la_Gestion()
    {
        var (_, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        mundo.Crear();
        var gestion = mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: [mundo.Centro.Id]);
        _emisor.DetalleReal = DetalleReal(empresaIdsParaGestion: [Guid.NewGuid()]);

        var tareas = await Consultar(gestionId: gestion.Id);

        tareas!.Select(t => t.Tipo).Should().Equal(
            [TipoTareaPorHacer.CompletarGestion], "sin Visita, el Centro sin canal no da una tarea de averiguar el acceso");
        tareas.Should().OnlyContain(t => t.Fuente.Origen == OrigenTareaPorHacer.Gestion && t.Fuente.Id == gestion.Id);

        gestion.Completar(DateTime.UtcNow);
        (await Consultar(gestionId: gestion.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Desde_Gestiones_sale_la_misma_lista_que_desde_la_conversacion_y_solo_con_lo_del_hilo()
    {
        var (_, ajeno) = SembrarConversacion(empresaId: Guid.NewGuid());
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var entrante = Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id };
        var mundo = new MundoGestiones(_gestiones);
        // Competidoras del mismo Centro: una manual, una de otro hilo y una del hilo ya completada.
        mundo.Crear();
        mundo.Crear(ajeno.Id);
        mundo.Crear(mensaje.Id).Completar(DateTime.UtcNow);
        var gestion = mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Hilo = Hilo([entrante]) with { Id = conversacion.Id };

        var desdeHilo = await Consultar(conversacion.Id);
        var desdeGestion = await Consultar(gestionId: gestion.Id);

        desdeGestion.Should().BeEquivalentTo(desdeHilo, o => o.WithStrictOrdering());
        desdeGestion!.Select(t => t.Tipo).Should().Equal(
            TipoTareaPorHacer.ContestarMensaje, TipoTareaPorHacer.CompletarGestion);
        desdeGestion!.Where(t => t.Tipo == TipoTareaPorHacer.CompletarGestion).Should().ContainSingle()
            .Which.Fuente.Id.Should().Be(gestion.Id);
    }

    [Fact]
    public async Task Con_mas_de_una_pagina_de_Gestiones_pendientes_salen_todas_tambien_la_mas_antigua()
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        var creadas = Enumerable.Range(0, 101).Select(i => mundo.Crear(mensaje.Id, Ayer.AddMinutes(i))).ToList();
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id }]) with { Id = conversacion.Id };

        var tareas = await Consultar(gestionId: creadas[0].Id);

        tareas!.Where(t => t.Tipo == TipoTareaPorHacer.CompletarGestion).Select(t => t.Fuente.Id)
            .Should().Equal(creadas.Select(g => g.Id));
    }

    [Fact]
    public async Task El_listado_filtra_por_mensajes_de_origen_sin_exponerlos_y_una_lista_vacia_no_trae_nada()
    {
        var mundo = new MundoGestiones(_gestiones);
        mundo.Crear();
        mundo.Crear(Guid.NewGuid());
        var handler = mundo.Handler(centroIdsVisibles: null);

        (await handler.Handle(new ObtenerGestionesQuery(null, null, null, MensajeOrigenIds: []), CancellationToken.None))
            .Elementos.Should().BeEmpty();
        (await handler.Handle(new ObtenerGestionesQuery(null, null, null), CancellationToken.None))
            .Elementos.Should().HaveCount(2);
        typeof(GestionListaDto).GetProperty("MensajeOrigenId").Should().BeNull(
            "quien ve la Gestión puede no poder abrir su conversación");
    }

    [Fact]
    public async Task Un_Centro_se_consulta_una_sola_vez_lo_pida_una_Visita_o_una_Gestion()
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        mundo.Crear(mensaje.Id);
        mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Documentacion = _ => Documentacion(Guid.NewGuid());
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id }],
            visitas: [Visita(mundo.Centro.Id), Visita(mundo.Centro.Id, 5)]) with
        { Id = conversacion.Id };

        var tareas = await Consultar(conversacion.Id);

        _emisor.Enviadas.OfType<ObtenerCanalesGestionDeCentroQuery>().Should().ContainSingle();
        tareas!.Should().ContainSingle(t => t.Tipo == TipoTareaPorHacer.AveriguarAccesoAlCentro);
    }

    [Theory]
    [InlineData(false, PapelActivo.TenantDeOrigen)]
    [InlineData(true, PapelActivo.TenantDeOrigen)]
    [InlineData(false, PapelActivo.SinPapel)]
    [InlineData(true, PapelActivo.SinPapel)]
    public async Task Por_el_pipeline_el_Tenant_solo_Inbound_no_tiene_lista(bool soloInbound, PapelActivo papel)
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        var gestion = mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id }]) with { Id = conversacion.Id };

        var servicios = new ServiceCollection();
        servicios.AddMediatR(c => c.RegisterServicesFromAssemblyContaining<ObtenerQueHayQueHacerQuery>());
        servicios.AddTransient(typeof(IPipelineBehavior<,>), typeof(GuardaPorServicioBehavior<,>));
        servicios.AddSingleton<ICurrentUserService>(new UsuarioConPapel(papel));
        servicios.AddSingleton<IInvalidadorAlcance>(_invalidador);
        servicios.AddSingleton<ISesionPrivilegiadaActual>(_sesion);
        servicios.AddSingleton<ICoordenadaSesionPrivilegiada>(_sesion);
        servicios.AddSingleton<ITenantActual>(new TenantFijo());
        servicios.AddSingleton<ITenantSoloInbound>(new SoloInboundFijo(soloInbound));
        servicios.AddSingleton<ICriterioDeOutbound>(sp => new CriterioDeOutbound(sp));
        servicios.AddSingleton<IComunicacionesQueryContext>(_comunicaciones);
        servicios.AddSingleton<IGestionesQueryContext>(_gestiones);
        servicios.AddSingleton<MemoriasDeAutorizacion>();
        servicios.AddSingleton<LecturaConVisibilidad>();
        // Las consultas de origen contestan como si el hilo y la Gestión fueran visibles: el cierre es de GD-21.
        servicios.AddSingleton<IRequestHandler<ObtenerConversacionPorIdQuery, ConversacionDetalleDto?>>(new Origen(_emisor));
        servicios.AddSingleton<IRequestHandler<ObtenerGestionesQuery, ResultadoPaginado<GestionListaDto>>>(new Origen(_emisor));
        servicios.AddSingleton<IRequestHandler<ObtenerIntencionConversacionQuery, IntencionConversacionDto?>>(new Origen(_emisor));
        servicios.AddSingleton<IRequestHandler<ObtenerCanalesGestionDeCentroQuery, IReadOnlyList<CanalGestionResumenDto>>>(new Origen(_emisor));
        await using var proveedor = servicios.BuildServiceProvider();
        var mediador = proveedor.GetRequiredService<IMediator>();

        var desdeHilo = await mediador.Send(new ObtenerQueHayQueHacerQuery(ConversacionId: conversacion.Id));
        var desdeGestion = await mediador.Send(new ObtenerQueHayQueHacerQuery(GestionId: gestion.Id));

        if (soloInbound)
        {
            desdeHilo.Should().BeNull();
            desdeGestion.Should().BeNull();
            _emisor.Enviadas.Should().BeEmpty("se cierra antes de componer nada");
        }
        else
        {
            desdeHilo.Should().Contain(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje);
            desdeGestion.Should().BeEquivalentTo(desdeHilo);
        }
    }

    [Fact]
    public async Task Toda_la_composicion_va_en_una_sola_instantanea_con_la_cartera_descartada_dentro()
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        var gestion = mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Intencion = IntencionDeEntrar();
        _emisor.Documentacion = _ => Documentacion(Guid.NewGuid(), (Guid.NewGuid(), CoberturaDeVisita.Falta));
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id }],
            visitas: [Visita(mundo.Centro.Id)]) with
        { Id = conversacion.Id };

        await Consultar(gestionId: gestion.Id);

        _comunicaciones.InstantaneasAbiertas.Should().Be(1);
        _emisor.Enviadas.Select(e => e.GetType()).Distinct().Should().HaveCount(5, "control: se componen las cinco consultas");
        _emisor.FueraDeInstantanea.Should().BeEmpty();
        _invalidador.DentroDeInstantanea.Should().Equal([true, true], "se descarta al entrar y al salir, dentro de ella");
        _sesion.Revalidaciones.Should().BeEmpty("sin Sesión Privilegiada seleccionada no hay nada que revalidar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_una_Sesion_Privilegiada_seleccionada_solo_hay_lista_si_sigue_resolviendo(bool vigente)
    {
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = _ => vigente;
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante)]);

        var tareas = await Consultar(_emisor.Hilo.Id);

        _sesion.Revalidaciones.Should().Equal([true], "se revalida una vez, dentro de la instantánea");
        if (vigente)
        {
            tareas.Should().ContainSingle(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje);
        }
        else
        {
            tareas.Should().BeNull();
            _emisor.Enviadas.Should().BeEmpty("se cierra antes de componer nada");
        }
    }

    [Fact]
    public async Task Cada_intento_de_la_instantanea_revalida_la_Sesion_Privilegiada_y_descarta_la_cartera()
    {
        _comunicaciones.IntentosDeLaInstantaneaEstricta = 2;
        _sesion.HaySeleccionada = true;
        _sesion.Vigente = revalidacion => revalidacion == 1;
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante)]);

        var tareas = await Consultar(_emisor.Hilo.Id);

        tareas.Should().BeNull("la sesión se revocó entre el primer intento y su repetición");
        _sesion.Revalidaciones.Should().Equal(true, true);
        _invalidador.DentroDeInstantanea.Should().Equal([true, true, true, true], "al entrar y al salir de cada intento");
    }

    [Fact]
    public async Task En_un_mensaje_mixto_lo_ya_reclamado_no_se_vuelve_a_pedir()
    {
        var (trabajador, tipo) = (Guid.NewGuid(), Guid.NewGuid());
        var repetida = new SugerenciaGestionDetalleDto(
            Guid.NewGuid(), trabajador, null, tipo, null, "", 90, 90, 90, EsRepeticionSinConfirmar: true);
        var nueva = repetida with { Id = Guid.NewGuid(), TipoDocumentoId = Guid.NewGuid(), EsRepeticionSinConfirmar = false };
        // La misma pareja, sin ser repetición en un mensaje posterior: se descarta antes de fundir, así que sale esta.
        var confirmada = repetida with { Id = Guid.NewGuid(), EsRepeticionSinConfirmar = false };
        var posterior = Mensaje(DireccionMensaje.Entrante, 1, gestiones: [confirmada]);

        var tareas = await DelHilo(Hilo(
            [Mensaje(DireccionMensaje.Entrante, gestiones: [repetida, nueva]), posterior], EstadoConversacion.Resuelta));

        tareas.Select(t => (t.TipoDocumentoId, t.Fuente.Id == posterior.Id)).Should().Equal(
            (nueva.TipoDocumentoId, false), (tipo, true));
    }

    [Fact]
    public async Task La_repeticion_no_se_ofrece_aunque_lo_nuevo_del_mensaje_quede_fuera_de_cartera()
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var (propio, ajeno) = (Guid.NewGuid(), Guid.NewGuid());
        var sugerencia = new SugerenciaGestionCorreo(mensaje.Id, "Piden dos documentos", 90);
        var repetido = new DetalleSugerenciaGestionCorreo(sugerencia.Id, propio, Guid.NewGuid(), 90, 90);
        var nuevo = new DetalleSugerenciaGestionCorreo(sugerencia.Id, ajeno, Guid.NewGuid(), 90, 90);
        _comunicaciones.ListaSugerenciasGestionCorreo.Add(sugerencia);
        _comunicaciones.ListaDetallesSugerenciaGestionCorreo.AddRange([repetido, nuevo]);
        _comunicaciones.ListaClasificacionesRuidoDetalleGestion.Add(new ClasificacionRuidoDetalleGestion(repetido.Id, Guid.NewGuid()));
        Task<IReadOnlyList<TareaPorHacerDto>?> Propuestas(params Guid[] trabajadores)
        {
            _emisor.DetalleReal = DetalleReal([conversacion.EmpresaId!.Value], trabajadores);
            return Consultar(conversacion.Id);
        }

        (await Propuestas(propio, ajeno))!.Where(t => t.Tipo == TipoTareaPorHacer.RevisarGestionPropuesta)
            .Select(t => t.TrabajadorId).Should().Equal(ajeno);
        (await Propuestas(propio))!.Should().NotContain(t => t.Tipo == TipoTareaPorHacer.RevisarGestionPropuesta);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_la_misma_fecha_el_ultimo_mensaje_lo_decide_el_Id_y_no_el_orden_de_lectura(bool respuestaConElMayorId)
    {
        var empresaId = Guid.NewGuid();
        var (conversacion, entrante) = SembrarConversacion(empresaId);
        var saliente = new Mensaje(
            conversacion.Id, DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.test", "<p>Voy</p>", Ayer);
        var (menor, mayor) = (Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("f0000000-0000-0000-0000-000000000000"));
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.Id))!.SetValue(entrante, respuestaConElMayorId ? menor : mayor);
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.Id))!.SetValue(saliente, respuestaConElMayorId ? mayor : menor);
        _emisor.DetalleReal = DetalleReal([empresaId]);

        foreach (var orden in new[] { new[] { entrante, saliente }, [saliente, entrante] })
        {
            _comunicaciones.ListaMensajes.Clear();
            _comunicaciones.ListaMensajes.AddRange(orden);

            (await Consultar(conversacion.Id))!.Any(t => t.Tipo == TipoTareaPorHacer.ContestarMensaje)
                .Should().Be(!respuestaConElMayorId);
        }
    }

    [Fact]
    public async Task El_destino_es_el_del_canal_principal_y_nunca_la_etiqueta_de_proposito()
    {
        var hilo = Hilo([], visitas: [Visita(Guid.NewGuid())]);
        _emisor.Documentacion = _ => Documentacion(Guid.NewGuid(), (Guid.NewGuid(), CoberturaDeVisita.Falta));

        _emisor.Canales = [CanalPlataforma(plataforma: null, principal: true)];
        var sinResolver = await DelHilo(hilo);
        _emisor.Canales = [CanalCorreo() with { EsPrincipal = false }];
        var soloSecundario = await DelHilo(hilo);
        _emisor.Canales = [CanalCorreo() with { EsPrincipal = false }, CanalPlataforma("Plataforma Demo", principal: true)];
        var conPrincipal = await DelHilo(hilo);

        foreach (var tareas in new[] { sinResolver, soloSecundario })
        {
            tareas.Select(t => t.Tipo).Should().Equal(
                TipoTareaPorHacer.AveriguarAccesoAlCentro, TipoTareaPorHacer.PedirDocumento);
            tareas.Should().OnlyContain(t => t.Acceso == null);
        }
        conPrincipal.Should().ContainSingle().Which.Acceso!.Destino.Should().Be("Plataforma Demo");
    }

    [Fact]
    public async Task Sin_Visita_en_curso_o_futura_una_Gestion_no_pide_averiguar_como_se_entra()
    {
        var (conversacion, mensaje) = SembrarConversacion(empresaId: Guid.NewGuid());
        var mundo = new MundoGestiones(_gestiones);
        mundo.Crear(mensaje.Id);
        _emisor.GestionesReales = mundo.Handler(centroIdsVisibles: null);
        _emisor.Hilo = Hilo([Mensaje(DireccionMensaje.Entrante) with { Id = mensaje.Id }],
            EstadoConversacion.Resuelta, [Visita(mundo.Centro.Id, -5)]) with
        { Id = conversacion.Id };

        var tareas = await Consultar(conversacion.Id);

        tareas!.Select(t => t.Tipo).Should().Equal(TipoTareaPorHacer.CompletarGestion);
    }

    [Theory]
    [InlineData(EstadoConversacion.Resuelta)]
    [InlineData(EstadoConversacion.Cerrada)]
    public async Task En_un_hilo_terminado_no_se_pide_anotar_la_Visita(EstadoConversacion estado)
    {
        _emisor.Intencion = IntencionDeEntrar();

        (await DelHilo(Hilo([Mensaje(DireccionMensaje.Entrante)], estado))).Should().BeEmpty();
    }

    [Fact]
    public async Task Con_un_Trabajador_que_ya_no_se_lee_hay_que_averiguar_quien_entra()
    {
        _emisor.Documentacion = _ => Documentacion(Guid.NewGuid()) with { TrabajadoresNoEncontrados = 1 };
        _emisor.Canales = [CanalCorreo()];

        (await DelHilo(Hilo([], visitas: [Visita(Guid.NewGuid())])))
            .Select(t => t.Tipo).Should().Equal(TipoTareaPorHacer.AveriguarQuienEntra);
    }

    [Fact]
    public async Task Los_requisitos_de_la_Empresa_gestionada_tambien_son_tareas_sin_Trabajador()
    {
        var tipo = Guid.NewGuid();
        _emisor.Documentacion = _ => Documentacion(Guid.NewGuid()) with
        {
            Empresa = new SeccionDocumentacionDto(EstadoDocumento.Faltante, [Documento(tipo, CoberturaDeVisita.Falta, null)])
        };
        _emisor.Canales = [CanalCorreo()];

        var tareas = await DelHilo(Hilo([], visitas: [Visita(Guid.NewGuid())]));

        var tarea = tareas.Should().ContainSingle().Subject;
        (tarea.Tipo, tarea.TipoDocumentoId, tarea.TrabajadorId, tarea.TrabajadorNombre)
            .Should().Be((TipoTareaPorHacer.PedirDocumento, tipo, (Guid?)null, (string?)null));
    }

    [Fact]
    public async Task El_detalle_dice_a_quien_sale_la_respuesta_el_ultimo_que_escribio_por_correo()
    {
        var empresa = Guid.NewGuid();
        var (conversacion, _) = SembrarConversacion(empresa);
        Mensaje Llega(DireccionMensaje direccion, CanalConversacion canal, string remitente, DateTime fecha, string? externo)
        {
            var mensaje = new Mensaje(conversacion.Id, direccion, canal, remitente, "<p>Hola</p>", fecha, externo);
            _comunicaciones.ListaMensajes.Add(mensaje);
            return mensaje;
        }
        Llega(DireccionMensaje.Entrante, CanalConversacion.Correo, "primera@ejemplo.test", Ayer.AddHours(1), "graph-1");
        Llega(DireccionMensaje.Entrante, CanalConversacion.Correo, "ultima@ejemplo.test", Ayer.AddHours(2), "graph-2");
        Llega(DireccionMensaje.Saliente, CanalConversacion.Correo, "buzon@ejemplo.test", Ayer.AddHours(3), "graph-3");
        Llega(DireccionMensaje.Entrante, CanalConversacion.Correo, "sin-buzon@ejemplo.test", Ayer.AddHours(4), null);
        async Task<string?> Destinatario() =>
            (await DetalleReal([empresa]).Handle(new ObtenerConversacionPorIdQuery(conversacion.Id), CancellationToken.None))!.DestinatarioRespuesta;

        (await Destinatario()).Should().BeNull("sin buzón conectado la respuesta no sale por correo");

        conversacion.AsociarConexion(Guid.NewGuid(), "hilo-1");
        (await Destinatario()).Should().Be("ultima@ejemplo.test");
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

    private ObtenerConversacionPorIdQueryHandler DetalleReal(
        IReadOnlyList<Guid> empresaIdsParaGestion, IReadOnlyList<Guid>? trabajadorIds = null)
    {
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [], centroIdsVisibles: [], empresaIdsParaGestion: empresaIdsParaGestion,
            trabajadorIdsVisibles: trabajadorIds ?? []);
        return new ObtenerConversacionPorIdQueryHandler(
            new CentrosQueryContextFalso(), _comunicaciones, new TrabajadoresQueryContextFalso(),
            new TiposDocumentoQueryContextFalso(), new SinVisitas(),
            CaeManager.Application.DependencyInjection.ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(
                new DocumentosQueryContextFalso(), new Proyectos.ProyectosQueryContextFalso(), alcance),
            new EmpresasQueryContextFalso(), new Reclamaciones.ReclamacionesQueryContextFalso(), alcance,
            new SanitizadorIdentidad(), null!, Common.PoliticaNotaInternaPruebas.Con("GestorCae"),
            Common.LecturaConVisibilidadPruebas.Sobre(_comunicaciones));
    }

    private sealed class MundoGestiones(GestionesEnMemoria almacen)
    {
        private readonly Trabajador _trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "García", "77189989B");
        private readonly TipoDocumento _tipo = new("Aptitud médica", vigenciaMeses: null, aplicaVencimientoAutomatico: false,
            orden: 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);

        public Centro Centro { get; } = new(Guid.NewGuid(), Guid.NewGuid(), "Nave Norte");
        private readonly Centro _otroCentro = new(Guid.NewGuid(), Guid.NewGuid(), "Nave Sur");

        public Gestion CrearDeOtroCentro()
        {
            var gestion = new Gestion(_trabajador.Id, _otroCentro.Id, _tipo.Id, mensajeOrigenId: null);
            almacen.Lista.Add(gestion);
            return gestion;
        }

        public Gestion Crear(Guid? mensajeOrigenId = null, DateTime? creadaEnUtc = null)
        {
            var gestion = new Gestion(_trabajador.Id, Centro.Id, _tipo.Id, mensajeOrigenId);
            if (creadaEnUtc is { } fecha)
                typeof(EntidadBase).GetProperty(nameof(EntidadBase.CreadoEnUtc))!.SetValue(gestion, fecha);
            almacen.Lista.Add(gestion);
            return gestion;
        }

        public ObtenerGestionesQueryHandler Handler(IReadOnlyList<Guid>? centroIdsVisibles) => new(
            almacen,
            new TrabajadoresQueryContextFalso { ListaTrabajadores = { _trabajador } },
            new CentrosQueryContextFalso { ListaCentros = { Centro, _otroCentro } },
            new TiposDocumentoQueryContextFalso { ListaTiposDocumento = { _tipo } },
            new AlcanceDatosServiceFalso(tieneAccesoTotal: centroIdsVisibles is null, centroIdsVisibles: centroIdsVisibles));
    }

    private sealed class GestionesEnMemoria : IGestionesQueryContext
    {
        public List<Gestion> Lista { get; } = [];
        public IQueryable<Gestion> Gestiones => new Integraciones.TestAsyncQueryable<Gestion>(Lista.AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }

    private sealed class Origen(Emisor emisor) :
        IRequestHandler<ObtenerConversacionPorIdQuery, ConversacionDetalleDto?>,
        IRequestHandler<ObtenerGestionesQuery, ResultadoPaginado<GestionListaDto>>,
        IRequestHandler<ObtenerIntencionConversacionQuery, IntencionConversacionDto?>,
        IRequestHandler<ObtenerCanalesGestionDeCentroQuery, IReadOnlyList<CanalGestionResumenDto>>
    {
        public Task<ConversacionDetalleDto?> Handle(ObtenerConversacionPorIdQuery request, CancellationToken cancellationToken) =>
            emisor.Send(request, cancellationToken);
        public Task<ResultadoPaginado<GestionListaDto>> Handle(ObtenerGestionesQuery request, CancellationToken cancellationToken) =>
            emisor.Send(request, cancellationToken);
        public Task<IntencionConversacionDto?> Handle(ObtenerIntencionConversacionQuery request, CancellationToken cancellationToken) =>
            emisor.Send(request, cancellationToken);
        public Task<IReadOnlyList<CanalGestionResumenDto>> Handle(ObtenerCanalesGestionDeCentroQuery request, CancellationToken cancellationToken) =>
            emisor.Send(request, cancellationToken);
    }

    /// <summary><see cref="PapelActivo.SinPapel"/> es el de una Sesión Privilegiada.</summary>
    private sealed class UsuarioConPapel(PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>("GestorCae");
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(false);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class TenantFijo : ITenantActual
    {
        public Guid? TenantId { get; } = Guid.NewGuid();
    }

    private sealed class SoloInboundFijo(bool soloInbound) : ITenantSoloInbound
    {
        public Task<bool> EsSoloInboundAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(soloInbound);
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

    private sealed class Invalidador(ComunicacionesQueryContextFalso comunicaciones) : IInvalidadorAlcance
    {
        public List<bool> DentroDeInstantanea { get; } = [];
        public void Invalidar() => DentroDeInstantanea.Add(comunicaciones.DentroDeInstantanea);
    }

    /// <summary>Sin sesión seleccionada salvo que la prueba diga otra cosa. La memo falla: esta consulta no puede usarla.</summary>
    private sealed class SesionDePrueba(ComunicacionesQueryContextFalso comunicaciones)
        : ISesionPrivilegiadaActual, ICoordenadaSesionPrivilegiada
    {
        public bool HaySeleccionada { get; set; }

        /// <summary>Si la sesión resuelve en la revalidación número n (la primera es la 1).</summary>
        public Func<int, bool> Vigente { get; set; } = _ => true;

        /// <summary>Una por revalidación: si se hizo dentro de la instantánea.</summary>
        public List<bool> Revalidaciones { get; } = [];

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La memo de la Sesión Privilegiada no decide esta lectura.");

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default)
        {
            Revalidaciones.Add(comunicaciones.DentroDeInstantanea);
            return Task.FromResult<SesionPrivilegiadaActiva?>(Vigente(Revalidaciones.Count)
                ? new SesionPrivilegiadaActiva(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CapacidadPrivilegio.SoporteLectura, null)
                : null);
        }
    }

    /// <summary>Sustituye las consultas de origen; con un handler real puesto, decide él.</summary>
    private sealed class Emisor(ComunicacionesQueryContextFalso comunicaciones) : ISender
    {
        public List<object> FueraDeInstantanea { get; } = [];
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
            if (!comunicaciones.DentroDeInstantanea) FueraDeInstantanea.Add(request);
            object? respuesta = request switch
            {
                ObtenerConversacionPorIdQuery q => DetalleReal is null
                    ? (Hilo?.Id == q.Id ? Hilo : null)
                    : await DetalleReal.Handle(q, cancellationToken),
                ObtenerGestionesQuery q => GestionesReales is null
                    ? new ResultadoPaginado<GestionListaDto>([], 0, 1, q.TamanoPagina)
                    : await GestionesReales.Handle(q, cancellationToken),
                ObtenerDocumentacionVisitaQuery q => Consultada(q.VisitaId),
                ObtenerCanalesGestionDeCentroQuery => Canales,
                ObtenerIntencionConversacionQuery q => Hilo?.Id == q.ConversacionId ? Intencion : null,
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
