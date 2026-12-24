using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Queries.ObtenerAdjuntoParaDescarga;
using CaeManager.Application.Tests.Auditoria;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Comunicaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// La consulta exige visibilidad de la conversación y un rol efectivo de Comunicaciones para entregar
/// un adjunto. Cada entrega deja rastro antes de producirse (SEG-9, ASVS 4.0.3 V4.1.3, V4.2.1, V7.1.3 y V7.2.2).
/// </summary>
public class ObtenerAdjuntoParaDescargaQueryTests
{
    [Theory]
    [InlineData("Administrador")]
    [InlineData("DireccionCae")]
    [InlineData("CoordinadorCae")]
    [InlineData("GestorCae")]
    [InlineData("Consulta")]
    public async Task Un_rol_de_gestion_descarga_el_adjunto_de_triage_y_queda_registrado(string rol)
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Sin clasificar"));
        var registro = new RegistroAccesoDatoSensibleFalso();

        var resultado = await Handler(contexto, rol, registro).Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        resultado.Should().NotBeNull();
        registro.Registrados.Should().Equal((nameof(AdjuntoMensaje), adjunto.Id));
    }

    [Theory]
    [InlineData("Cliente")]
    [InlineData("RolQueTodaviaNoExiste")]
    [InlineData(null)]
    public async Task Fuera_de_la_gestion_el_adjunto_de_triage_no_se_entrega_ni_se_registra(string? rol)
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Sin clasificar"));
        var registro = new RegistroAccesoDatoSensibleFalso();

        var resultado = await Handler(contexto, rol, registro).Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        resultado.Should().BeNull();
        registro.Registrados.Should().BeEmpty("sin entrega no hay acceso que registrar");
    }

    [Theory]
    [InlineData(true, "Cliente", false)]
    [InlineData(false, "Cliente", false)]
    [InlineData(true, "GestorCae", true)]
    [InlineData(false, "Consulta", true)]
    public async Task Un_adjunto_con_ancla_visible_solo_se_entrega_y_registra_con_rol_de_Comunicaciones(
        bool ancladoAClienteEmpresarial, string rol, bool permitido)
    {
        var anclaId = Guid.NewGuid();
        var conversacion = ancladoAClienteEmpresarial
            ? new Conversacion("Con Cliente empresarial", anclaId)
            : new Conversacion("Con Empresa contraparte", empresaId: anclaId);
        var (contexto, adjunto) = Escenario(conversacion);
        var registro = new RegistroAccesoDatoSensibleFalso();
        var handler = new ObtenerAdjuntoParaDescargaQueryHandler(
            contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [anclaId], empresaIdsParaGestion: [anclaId]),
            new CurrentUserServiceFalso(rol: rol), registro);

        var resultado = await handler.Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        if (permitido)
        {
            resultado.Should().NotBeNull();
            registro.Registrados.Should().Equal((nameof(AdjuntoMensaje), adjunto.Id));
        }
        else
        {
            resultado.Should().BeNull();
            registro.Registrados.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Sin_rol_efectivo_un_hilo_anclado_tampoco_se_entrega_porque_no_se_podria_registrar()
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Con Cliente", Guid.NewGuid()));
        var registro = new RegistroAccesoDatoSensibleFalso();

        var resultado = await Handler(contexto, rol: null, registro).Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        resultado.Should().BeNull();
        registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_hilo_de_un_Cliente_fuera_de_cartera_no_se_entrega_ni_se_registra()
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Con Cliente", Guid.NewGuid()));
        var registro = new RegistroAccesoDatoSensibleFalso();
        var handler = new ObtenerAdjuntoParaDescargaQueryHandler(
            contexto, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: []),
            new CurrentUserServiceFalso(rol: "Administrador"), registro);

        (await handler.Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None))
            .Should().BeNull();
        registro.Registrados.Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_registro_posible_el_adjunto_no_se_entrega()
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Sin clasificar"));
        var handler = Handler(contexto, "GestorCae", new RegistroAccesoDatoSensibleFalso(falla: true));

        var accion = () => handler.Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        await accion.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task Una_imagen_en_linea_se_sigue_descargando_aunque_no_cuente_en_la_lista_ni_en_el_reparto()
    {
        // Las imágenes en línea salen del recuento y del reparto, pero el cuerpo del correo las cita y un DNI pegado en
        // el cuerpo se tiene que poder abrir: la descarga por Id no filtra IsInline.
        var conversacion = new Conversacion("Sin clasificar");
        var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "remitente@ejemplo.com", "Firma");
        var adjunto = new AdjuntoMensaje(mensaje.Id, "image001.png", "image/png", 2048, "adjuntos/image001.png", isInline: true);
        var contexto = new ComunicacionesQueryContextFalso();
        contexto.ListaConversaciones.Add(conversacion);
        contexto.ListaMensajes.Add(mensaje);
        contexto.ListaAdjuntosMensaje.Add(adjunto);
        var registro = new RegistroAccesoDatoSensibleFalso();

        var resultado = await Handler(contexto, "GestorCae", registro).Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        resultado.Should().NotBeNull();
        registro.Registrados.Should().Equal((nameof(AdjuntoMensaje), adjunto.Id));
    }

    [Theory]
    [InlineData("Administrador", true)]
    [InlineData("DireccionCae", true)]
    [InlineData("CoordinadorCae", true)]
    [InlineData("GestorCae", true)]
    [InlineData("Consulta", false)]
    public async Task El_paquete_documental_de_una_Visita_sigue_la_regla_de_rol_de_su_descarga(string rol, bool permitido)
    {
        var (contexto, adjunto) = Escenario(
            new Conversacion("Solicitud de visita"), DireccionMensaje.Saliente, RemitentesSinEnvioReal.PaqueteAutomatico);
        var registro = new RegistroAccesoDatoSensibleFalso();

        var resultado = await Handler(contexto, rol, registro).Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        if (permitido)
        {
            resultado.Should().NotBeNull();
            registro.Registrados.Should().Equal((nameof(AdjuntoMensaje), adjunto.Id));
        }
        else
        {
            resultado.Should().BeNull();
            registro.Registrados.Should().BeEmpty("sin entrega no hay acceso que registrar");
        }
    }

    [Theory]
    // El paquete automático usó antes otro buzón del dominio reservado, y esos mensajes siguen guardados.
    [InlineData(DireccionMensaje.Saliente, "otro-buzon" + RemitentesSinEnvioReal.DominioReservado, false)]
    [InlineData(DireccionMensaje.Saliente, "gestion@ejemplo.com", true)]
    // Lo que declara un correo entrante no lo convierte en el paquete.
    [InlineData(DireccionMensaje.Entrante, "talveg-automatico" + RemitentesSinEnvioReal.DominioReservado, true)]
    public async Task Consulta_solo_deja_de_descargar_lo_que_TALVEG_adjunta_al_hilo(
        DireccionMensaje direccion, string remitente, bool permitido)
    {
        var (contexto, adjunto) = Escenario(new Conversacion("Solicitud de visita"), direccion, remitente);

        var resultado = await Handler(contexto, "Consulta", new RegistroAccesoDatoSensibleFalso())
            .Handle(new ObtenerAdjuntoParaDescargaQuery(adjunto.Id), CancellationToken.None);

        (resultado is not null).Should().Be(permitido);
    }

    private static ObtenerAdjuntoParaDescargaQueryHandler Handler(
        ComunicacionesQueryContextFalso contexto, string? rol, RegistroAccesoDatoSensibleFalso registro) =>
        new(contexto, new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(rol: rol), registro);

    private static (ComunicacionesQueryContextFalso Contexto, AdjuntoMensaje Adjunto) Escenario(
        Conversacion conversacion, DireccionMensaje direccion = DireccionMensaje.Entrante, string remitente = "remitente@ejemplo.com")
    {
        var mensaje = conversacion.AgregarMensaje(direccion, CanalConversacion.Correo, remitente, "Adjunto");
        var adjunto = new AdjuntoMensaje(mensaje.Id, "certificado.pdf", "application/pdf", 1024, "adjuntos/certificado.pdf");
        var contexto = new ComunicacionesQueryContextFalso();
        contexto.ListaConversaciones.Add(conversacion);
        contexto.ListaMensajes.Add(mensaje);
        contexto.ListaAdjuntosMensaje.Add(adjunto);
        return (contexto, adjunto);
    }
}
