using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerRecordatorioPropuestoConversacion;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Visitas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Vista «Propuestas» de la bandeja (lienzo «Pulida: bandeja de la cartera», L-16; decisión D3: reutiliza los recordatorios propuestos que ya
/// existen). <c>SoloConRecordatorioPropuesto</c> deja las conversaciones con un recordatorio propuesto pendiente, con la definición única de
/// <c>RecordatoriosPropuestosPendientes</c>, la misma que usa la fila «Propuesto» del hilo; se suma con AND a la visibilidad (R-3a) y a los
/// demás filtros, y nunca amplía lo que se ve. El recuento de la vista es esta misma consulta con una sola fila (<c>TamanoPagina: 1</c>).
/// </summary>
public class ObtenerConversacionesVistaPropuestasTests
{
    private static readonly DateTime Ahora = new(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);
    private static readonly CalendarioLaboralOperadorCae Calendario = new([]);

    private sealed class Escenario
    {
        public Guid EmpresaVisible { get; } = Guid.NewGuid();
        public Guid EmpresaOtra { get; } = Guid.NewGuid();
        public ComunicacionesQueryContextFalso Comunicaciones { get; } = new();

        /// <summary>Esperando respuesta, con su propuesta Pendiente y vigente, en la cartera: la única que la vista debe listar.</summary>
        public Guid ConPropuestaPendiente { get; }

        public Guid SinPropuesta { get; }
        public Guid PropuestaDescartada { get; }
        public Guid PropuestaAprobada { get; }
        public Guid EsperaTerminada { get; }
        public Guid EsperaNueva { get; }
        public Guid PropuestaDeOtraCartera { get; }

        public Escenario()
        {
            ConPropuestaPendiente = Esperando("Con propuesta pendiente", EmpresaVisible, out _).Id;
            SinPropuesta = Esperando("Esperando sin propuesta", EmpresaVisible, out _, conPropuesta: false).Id;

            Esperando("Propuesta descartada", EmpresaVisible, out var descartada);
            descartada!.Descartar(Ahora).EsExitoso.Should().BeTrue();
            PropuestaDescartada = descartada.ConversacionId;

            Esperando("Propuesta aprobada", EmpresaVisible, out var aprobada);
            aprobada!.Aprobar(Ahora).EsExitoso.Should().BeTrue();
            PropuestaAprobada = aprobada.ConversacionId;

            // La conversación salió de la espera para la que se hizo la propuesta (llegó la respuesta y se reabrió): sigue Pendiente en
            // la tabla, pero ya no toca.
            var terminada = Esperando("Espera terminada", EmpresaVisible, out _);
            terminada.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();
            EsperaTerminada = terminada.Id;

            // Volvió a esperar, pero en una espera nueva: la propuesta de la espera anterior no vale para ella.
            var nueva = Esperando("Espera nueva", EmpresaVisible, out _);
            nueva.CambiarEstado(EstadoConversacion.Abierta).EsExitoso.Should().BeTrue();
            nueva.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, Ahora.AddDays(-1)).EsExitoso.Should().BeTrue();
            EsperaNueva = nueva.Id;

            PropuestaDeOtraCartera = Esperando("Propuesta de otra cartera", EmpresaOtra, out _).Id;
        }

        private Conversacion Esperando(string asunto, Guid empresaId, out PropuestaRecordatorioConversacion? propuesta, bool conPropuesta = true)
        {
            var conversacion = new Conversacion(asunto, empresaId: empresaId);
            // Los mensajes van antes de entrar en la espera: un entrante posterior la terminaría.
            Comunicaciones.ListaMensajes.Add(conversacion.AgregarMensaje(
                DireccionMensaje.Entrante, CanalConversacion.Correo, $"contacto-{asunto.Length}@ejemplo.test", "<p>Texto.</p>", Ahora.AddDays(-11), "ext-1"));
            conversacion.CambiarEstado(EstadoConversacion.EsperandoRespuestaExterna, Ahora.AddDays(-10)).EsExitoso.Should().BeTrue();
            Comunicaciones.ListaConversaciones.Add(conversacion);

            propuesta = conPropuesta ? PropuestaRecordatorioConversacion.ProponerSiCorresponde(conversacion, Ahora, Calendario) : null;
            if (propuesta is not null) Comunicaciones.ListaPropuestasRecordatorioConversacion.Add(propuesta);
            return conversacion;
        }

        public Task<ResultadoPaginado<ConversacionListaDto>> Lista(ObtenerConversacionesQuery consulta, params Guid[] empresasEnCartera) =>
            new ObtenerConversacionesQueryHandler(
                new EmpresasQueryContextFalso(), Comunicaciones, new IntegracionesQueryContextFalso(), new CentrosQueryContextFalso(),
                new GestionesVacias(), new VisitasVacias(),
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [], empresaIdsVisibles: empresasEnCartera.Length == 0 ? [EmpresaVisible] : empresasEnCartera),
                new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"), new SinTenant(), LecturaConVisibilidadPruebas.Sobre(Comunicaciones))
                .Handle(consulta, CancellationToken.None);
    }

    [Fact]
    public async Task La_vista_lista_exactamente_las_conversaciones_con_una_propuesta_pendiente_de_una_espera_vigente()
    {
        var escenario = new Escenario();

        var resultado = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true));

        resultado.Elementos.Select(c => c.Id).Should().Equal(
            [escenario.ConPropuestaPendiente],
            "sin propuesta, descartada, aprobada, con la espera terminada o con una espera nueva no hay nada que revisar");
        resultado.Elementos.Single().RecordatorioPropuesto.Should().BeTrue();
    }

    [Fact]
    public async Task El_recuento_de_la_vista_es_la_misma_consulta_con_una_sola_fila_y_coincide_con_la_lista()
    {
        var escenario = new Escenario();

        var lista = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true));
        var recuento = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true, Pagina: 1, TamanoPagina: 1));

        recuento.TotalElementos.Should().Be(1).And.Be(lista.TotalElementos);
    }

    [Fact]
    public async Task Una_propuesta_de_una_conversacion_fuera_de_la_cartera_no_sale_en_la_lista_ni_en_el_recuento()
    {
        var escenario = new Escenario();

        // Control del instrumento: las dos Empresas del escenario tienen una propuesta pendiente de verdad, y quien tiene la otra en su
        // cartera la ve. Sin esto, «no sale» podría deberse a que no hay nada que listar.
        (await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true), escenario.EmpresaOtra))
            .Elementos.Select(c => c.Id).Should().Equal([escenario.PropuestaDeOtraCartera]);

        // La cartera tiene solo una de las dos Empresas con propuesta pendiente (y, en ella, conversaciones sin propuesta pendiente).
        var lista = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true), escenario.EmpresaVisible);
        var recuento = await escenario.Lista(
            new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true, TamanoPagina: 1), escenario.EmpresaVisible);

        lista.Elementos.Select(c => c.Id).Should().Equal([escenario.ConPropuestaPendiente],
            "solo la propuesta de la Empresa en cartera: la de la otra queda fuera por la cartera, y las demás de la cartera por el filtro");
        lista.TotalElementos.Should().Be(1);
        recuento.TotalElementos.Should().Be(1, "el recuento sale de la misma visibilidad que la lista");
        recuento.Elementos.Select(c => c.Id).Should().Equal([escenario.ConPropuestaPendiente]);
    }

    /// <summary>
    /// Con buzón conectado, el recordatorio solo puede salir si hay un entrante de correo al que responder: si el único con id
    /// externo es de WhatsApp vinculado, la propuesta Pendiente no se lista ni se cuenta.
    /// </summary>
    [Theory]
    [InlineData(CanalConversacion.WhatsApp, 0)]
    [InlineData(CanalConversacion.Correo, 1)]
    public async Task Con_buzon_conectado_la_vista_solo_lista_las_que_tienen_a_quien_responder(CanalConversacion canalDelEntrante, int esperadas)
    {
        var escenario = new Escenario();
        var conversacion = escenario.Comunicaciones.ListaConversaciones.Single(c => c.Id == escenario.ConPropuestaPendiente);
        conversacion.AsociarConexion(Guid.NewGuid(), "hilo-1");
        escenario.Comunicaciones.ListaMensajes.RemoveAll(m => m.ConversacionId == conversacion.Id);
        escenario.Comunicaciones.ListaMensajes.Add(new Mensaje(
            conversacion.Id, DireccionMensaje.Entrante, canalDelEntrante, "contacto", "Hola", Ahora.AddDays(-11), "ext-1"));

        var vista = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true));

        vista.TotalElementos.Should().Be(esperadas);
        vista.Elementos.Should().HaveCount(esperadas);
    }

    [Fact]
    public async Task Con_dos_entrantes_del_mismo_instante_el_destinatario_desempata_por_Id_como_la_fila_del_hilo()
    {
        var escenario = new Escenario();
        var conversacion = escenario.Comunicaciones.ListaConversaciones.Single(c => c.Id == escenario.ConPropuestaPendiente);
        var instante = Ahora.AddDays(-10.5);
        var uno = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "uno@empresa.example", "<p>a</p>", instante, "ext-a");
        var otro = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "otro@empresa.example", "<p>b</p>", instante, "ext-b");
        var (menor, mayor) = uno.Id.CompareTo(otro.Id) < 0 ? (uno, otro) : (otro, uno);
        // El de Id menor va primero: un orden estable sin desempate (o con el desempate al revés) se quedaría con él.
        escenario.Comunicaciones.ListaMensajes.AddRange([menor, mayor]);

        var fila = (await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true))).Elementos.Single();

        fila.RecordatorioPropuestoDestinatario.Should().Be(mayor.Remitente, "FechaUtc desc y, a igual fecha, Id desc");
        var dto = await new ObtenerRecordatorioPropuestoConversacionQueryHandler(
                escenario.Comunicaciones, new AlcanceDatosServiceFalso(), LecturaConVisibilidadPruebas.Sobre(escenario.Comunicaciones))
            .Handle(new ObtenerRecordatorioPropuestoConversacionQuery(conversacion.Id), CancellationToken.None);
        dto!.Destinatario.Should().Be(fila.RecordatorioPropuestoDestinatario, "la fila de la lista y la del hilo desempatan igual");
    }

    [Fact]
    public async Task La_propuesta_de_otra_cartera_solo_la_ve_quien_la_tiene_en_su_cartera()
    {
        var escenario = new Escenario();

        var conAmbas = await escenario.Lista(
            new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true), escenario.EmpresaVisible, escenario.EmpresaOtra);
        var soloLaOtra = await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true), escenario.EmpresaOtra);

        conAmbas.Elementos.Select(c => c.Id).Should().BeEquivalentTo([escenario.ConPropuestaPendiente, escenario.PropuestaDeOtraCartera]);
        soloLaOtra.Elementos.Select(c => c.Id).Should().Equal(escenario.PropuestaDeOtraCartera);
    }

    [Fact]
    public async Task Sin_el_filtro_la_lista_no_cambia_y_las_filas_no_llevan_propuesta()
    {
        var escenario = new Escenario();

        var resultado = await escenario.Lista(new ObtenerConversacionesQuery());

        resultado.Elementos.Should().HaveCount(6, "las seis de la cartera; la de otra cartera la deja fuera R-3a");
        resultado.Elementos.Should().OnlyContain(c => !c.RecordatorioPropuesto && c.RecordatorioPropuestoDestinatario == null,
            "la fila solo pregunta por propuestas en la vista «Propuestas»");
    }

    [Fact]
    public async Task El_filtro_se_suma_con_AND_al_grupo_de_estados_y_nunca_amplia_lo_visible()
    {
        var escenario = new Escenario();

        var archivadas = await escenario.Lista(new ObtenerConversacionesQuery(
            GrupoEstado: GrupoEstadoConversacion.Archivadas, SoloConRecordatorioPropuesto: true));
        var abiertas = await escenario.Lista(new ObtenerConversacionesQuery(
            GrupoEstado: GrupoEstadoConversacion.Abiertas, SoloConRecordatorioPropuesto: true));
        var mias = await escenario.Lista(new ObtenerConversacionesQuery(
            SoloAsignadasAMi: true, SoloConRecordatorioPropuesto: true));

        archivadas.Elementos.Should().BeEmpty("una propuesta solo existe en una espera viva");
        abiertas.Elementos.Select(c => c.Id).Should().Equal(escenario.ConPropuestaPendiente);
        mias.Elementos.Should().BeEmpty("ninguna está asignada al usuario de la sesión");
    }

    [Fact]
    public async Task La_fila_trae_a_quien_saldria_el_recordatorio_el_ultimo_entrante_con_id_externo()
    {
        var escenario = new Escenario();
        var conversacion = escenario.Comunicaciones.ListaConversaciones.Single(c => c.Id == escenario.ConPropuestaPendiente);
        // Un entrante más reciente sin id externo y un saliente posterior no cuentan: el envío responde al último entrante con id externo.
        escenario.Comunicaciones.ListaMensajes.AddRange([
            conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "real@empresa.example", "<p>b</p>", Ahora.AddDays(-10.5), "ext-2"),
            conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "sin-id@empresa.example", "<p>c</p>", Ahora.AddDays(-10.4)),
            conversacion.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "buzon@operador.example", "<p>d</p>", Ahora.AddDays(-10.3), "ext-3")]);

        var fila = (await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true))).Elementos.Single();

        fila.RecordatorioPropuestoDestinatario.Should().Be("real@empresa.example");

        var dto = await new ObtenerRecordatorioPropuestoConversacionQueryHandler(
                escenario.Comunicaciones, new AlcanceDatosServiceFalso(), LecturaConVisibilidadPruebas.Sobre(escenario.Comunicaciones))
            .Handle(new ObtenerRecordatorioPropuestoConversacionQuery(conversacion.Id), CancellationToken.None);
        dto!.Destinatario.Should().Be(fila.RecordatorioPropuestoDestinatario, "el «Para» de la fila es el del hilo que se abre al revisar");
    }

    [Fact]
    public async Task La_lista_y_la_fila_del_hilo_comparten_la_definicion_de_propuesta_pendiente()
    {
        var escenario = new Escenario();

        var enLaVista = (await escenario.Lista(new ObtenerConversacionesQuery(SoloConRecordatorioPropuesto: true)))
            .Elementos.Select(c => c.Id).ToHashSet();

        var hilo = new ObtenerRecordatorioPropuestoConversacionQueryHandler(
                escenario.Comunicaciones, new AlcanceDatosServiceFalso(), LecturaConVisibilidadPruebas.Sobre(escenario.Comunicaciones));
        // Solo las de la cartera: la fila del hilo decide con el alcance del hilo (un alcance total aquí), no con el de la lista.
        foreach (var conversacion in escenario.Comunicaciones.ListaConversaciones.Where(c => c.EmpresaId == escenario.EmpresaVisible))
        {
            var conFila = await hilo.Handle(new ObtenerRecordatorioPropuestoConversacionQuery(conversacion.Id), CancellationToken.None) is not null;
            enLaVista.Contains(conversacion.Id).Should().Be(conFila,
                $"«{conversacion.Asunto}»: la vista «Propuestas» y la fila «Propuesto» del hilo no pueden discrepar");
        }
    }

    private sealed class VisitasVacias : IVisitasQueryContext
    {
        public IQueryable<Visita> Visitas => new TestAsyncQueryable<Visita>(new List<Visita>().AsQueryable());
        public IQueryable<VisitaTrabajador> VisitasTrabajadores => throw new NotSupportedException();
    }

    private sealed class GestionesVacias : IGestionesQueryContext
    {
        public IQueryable<Gestion> Gestiones => new TestAsyncQueryable<Gestion>(new List<Gestion>().AsQueryable());
        public IQueryable<GestionAutomatica> GestionesAutomaticas => throw new NotSupportedException();
        public IQueryable<PasoGestionAutomatica> PasosGestionAutomatica => throw new NotSupportedException();
    }

    private sealed class SinTenant : ITenantActual
    {
        public Guid? TenantId => null;
    }
}
