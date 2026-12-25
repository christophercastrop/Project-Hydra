using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversaciones;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Visitas;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Gestiones;
using CaeManager.Domain.Visitas;
using FluentAssertions;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Chips de canal de la bandeja (lienzo «Pulida: bandeja de la cartera», L-10; D1 del 2026-11-17): <see cref="ObtenerConversacionesQuery.Canal"/>
/// deja en la lista solo las conversaciones de ese canal y, sin canal, todas. Es un filtro que se suma con AND a la visibilidad: nunca
/// amplía lo que se ve. El test lo fija en esta capa porque la pantalla solo comprueba que manda el canal, no que el servidor lo aplique.
/// </summary>
public class ObtenerConversacionesFiltroCanalTests
{
    private static readonly DateTime Fecha = new(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc);

    private static (ObtenerConversacionesQueryHandler Handler, Guid CorreoA, Guid CorreoB, Guid WhatsApp) Escenario()
    {
        var comunicaciones = new ComunicacionesQueryContextFalso();

        var correoA = new Conversacion("Certificado de la contrata");
        var correoB = new Conversacion("Alta de un trabajador");
        var whatsApp = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId: null, ejecutivoId: null);
        comunicaciones.ListaConversaciones.AddRange([correoA, correoB, whatsApp]);
        comunicaciones.ListaMensajes.AddRange([
            new Mensaje(correoA.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "uno@ejemplo.test", "<p>Uno</p>", Fecha),
            new Mensaje(correoB.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "dos@ejemplo.test", "<p>Dos</p>", Fecha),
            new Mensaje(whatsApp.Id, DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "Aviso", Fecha)]);

        var handler = new ObtenerConversacionesQueryHandler(
            new EmpresasQueryContextFalso(), comunicaciones, new IntegracionesQueryContextFalso(), new CentrosQueryContextFalso(),
            new GestionesVacias(), new VisitasVacias(), new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(Guid.NewGuid(), "GestorCae"),
            new SinTenant(), LecturaConVisibilidadPruebas.Sobre(comunicaciones));
        return (handler, correoA.Id, correoB.Id, whatsApp.Id);
    }

    [Fact]
    public async Task Sin_canal_devuelve_las_conversaciones_de_todos_los_canales()
    {
        var (handler, correoA, correoB, whatsApp) = Escenario();

        var resultado = await handler.Handle(new ObtenerConversacionesQuery(), CancellationToken.None);

        resultado.TotalElementos.Should().Be(3);
        resultado.Elementos.Select(c => c.Id).Should().BeEquivalentTo([correoA, correoB, whatsApp]);
    }

    [Fact]
    public async Task Con_el_canal_Correo_devuelve_solo_las_de_correo()
    {
        var (handler, correoA, correoB, _) = Escenario();

        var resultado = await handler.Handle(new ObtenerConversacionesQuery(Canal: CanalConversacion.Correo), CancellationToken.None);

        resultado.TotalElementos.Should().Be(2);
        resultado.Elementos.Select(c => c.Id).Should().BeEquivalentTo([correoA, correoB]);
        resultado.Elementos.Should().OnlyContain(c => c.Canal == CanalConversacion.Correo);
    }

    [Fact]
    public async Task Con_el_canal_WhatsApp_devuelve_solo_las_de_WhatsApp()
    {
        var (handler, _, _, whatsApp) = Escenario();

        var resultado = await handler.Handle(new ObtenerConversacionesQuery(Canal: CanalConversacion.WhatsApp), CancellationToken.None);

        resultado.TotalElementos.Should().Be(1);
        resultado.Elementos.Should().ContainSingle().Which.Id.Should().Be(whatsApp);
        resultado.Elementos.Single().Canal.Should().Be(CanalConversacion.WhatsApp);
    }

    [Fact]
    public async Task El_canal_se_suma_a_los_demas_filtros_con_AND()
    {
        var (handler, _, _, whatsApp) = Escenario();

        var whatsAppSinAsignar = await handler.Handle(
            new ObtenerConversacionesQuery(Canal: CanalConversacion.WhatsApp, SoloSinAsignar: true), CancellationToken.None);
        var correoConLaBusquedaDeWhatsApp = await handler.Handle(
            new ObtenerConversacionesQuery(Canal: CanalConversacion.Correo, Busqueda: "WhatsApp"), CancellationToken.None);

        whatsAppSinAsignar.Elementos.Should().ContainSingle().Which.Id.Should().Be(whatsApp, "la de WhatsApp no tiene Gestor CAE asignado");
        correoConLaBusquedaDeWhatsApp.TotalElementos.Should().Be(0, "el canal no amplía lo que deja pasar otro filtro");
    }

    /// <summary>Cada consulta con lo que cuenta en <see cref="EscenarioDeRecuentos"/>; ninguna cuenta cero, que saldría por «total == 0» sin probar <c>SoloRecuento</c>.</summary>
    public static TheoryData<ObtenerConversacionesQuery, int> ConsultasContadas => new()
    {
        { new ObtenerConversacionesQuery(), 4 },
        { new ObtenerConversacionesQuery(Canal: CanalConversacion.Correo), 3 },
        { new ObtenerConversacionesQuery(Canal: CanalConversacion.WhatsApp), 1 },
        { new ObtenerConversacionesQuery(GrupoEstado: GrupoEstadoConversacion.Abiertas), 3 },
        { new ObtenerConversacionesQuery(GrupoEstado: GrupoEstadoConversacion.Archivadas), 1 },
        { new ObtenerConversacionesQuery(SoloSinAsignar: true), 3 },
        { new ObtenerConversacionesQuery(SoloAsignadasAMi: true), 1 },
        { new ObtenerConversacionesQuery(SoloEsperandoCliente: true), 1 },
        { new ObtenerConversacionesQuery(Busqueda: "trabajador"), 1 },
    };

    [Theory]
    [MemberData(nameof(ConsultasContadas))]
    public async Task Solo_recuento_cuenta_lo_mismo_que_la_lista_y_no_trae_filas(ObtenerConversacionesQuery consulta, int esperadas)
    {
        var (handler, _) = EscenarioDeRecuentos();

        var lista = await handler.Handle(consulta, CancellationToken.None);
        var recuento = await handler.Handle(consulta with { SoloRecuento = true }, CancellationToken.None);

        lista.TotalElementos.Should().Be(esperadas);
        lista.Elementos.Should().HaveCount(esperadas);
        recuento.TotalElementos.Should().Be(esperadas);
        recuento.Elementos.Should().BeEmpty();
    }

    [Fact]
    public async Task Solo_recuento_no_lee_los_mensajes_que_la_lista_si_necesita()
    {
        var (handler, comunicaciones) = EscenarioDeRecuentos();
        comunicaciones.ExcepcionAlLeerMensajes = new InvalidOperationException("Se han leído los mensajes.");
        var consulta = new ObtenerConversacionesQuery(GrupoEstado: GrupoEstadoConversacion.Abiertas);

        var recuento = await handler.Handle(consulta with { SoloRecuento = true }, CancellationToken.None);
        var lista = () => handler.Handle(consulta, CancellationToken.None);

        recuento.TotalElementos.Should().Be(3);
        await lista.Should().ThrowAsync<InvalidOperationException>("control del instrumento: la lista sí lee los mensajes de sus filas");
    }

    private static (ObtenerConversacionesQueryHandler Handler, ComunicacionesQueryContextFalso Comunicaciones) EscenarioDeRecuentos()
    {
        var comunicaciones = new ComunicacionesQueryContextFalso();
        var usuarioId = Guid.NewGuid();

        var asignada = new Conversacion("Certificado de la contrata");
        asignada.Asignar(usuarioId);
        var respondida = new Conversacion("Alta de un trabajador");
        var resuelta = new Conversacion("Visita terminada");
        resuelta.CambiarEstado(EstadoConversacion.Resuelta).EsExitoso.Should().BeTrue();
        var whatsApp = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId: null, ejecutivoId: null);
        comunicaciones.ListaConversaciones.AddRange([asignada, respondida, resuelta, whatsApp]);
        comunicaciones.ListaMensajes.AddRange([
            new Mensaje(asignada.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "uno@ejemplo.test", "<p>Uno</p>", Fecha),
            new Mensaje(respondida.Id, DireccionMensaje.Saliente, CanalConversacion.Correo, "dos@ejemplo.test", "<p>Dos</p>", Fecha),
            new Mensaje(resuelta.Id, DireccionMensaje.Entrante, CanalConversacion.Correo, "tres@ejemplo.test", "<p>Tres</p>", Fecha),
            new Mensaje(whatsApp.Id, DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "Aviso", Fecha)]);

        var handler = new ObtenerConversacionesQueryHandler(
            new EmpresasQueryContextFalso(), comunicaciones, new IntegracionesQueryContextFalso(), new CentrosQueryContextFalso(),
            new GestionesVacias(), new VisitasVacias(), new AlcanceDatosServiceFalso(), new CurrentUserServiceFalso(usuarioId, "GestorCae"),
            new SinTenant(), LecturaConVisibilidadPruebas.Sobre(comunicaciones));
        return (handler, comunicaciones);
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
