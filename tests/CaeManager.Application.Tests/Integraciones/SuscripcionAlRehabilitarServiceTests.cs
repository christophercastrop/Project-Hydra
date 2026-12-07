using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace CaeManager.Application.Tests.Integraciones;

public class SuscripcionAlRehabilitarServiceTests
{
    private const string Correo = "persona@ejemplo.test";

    [Fact]
    public async Task El_fallo_al_guardar_la_marca_registra_la_conexion_sin_adjuntar_la_excepcion()
    {
        var registro = new RegistroQueCapturaTodo<SuscripcionAlRehabilitarService>();
        var excepcion = new InvalidOperationException($"Falló el guardado de {Correo}.");
        var trabajo = new UnitOfWorkFalso { ExcepcionAlGuardar = excepcion };
        var descarte = new DescarteContado();
        var graph = new Microsoft365GraphClientFalso();
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        var conexion = ConexionIntegracion.CrearBuzonCompartido("cae@tenant.test", "Buzón CAE", Guid.NewGuid().ToString(), Guid.NewGuid());
        suscripciones.Agregar(new SuscripcionWebhook(conexion.Id, "sub-expirada", "estado", DateTime.UtcNow.AddDays(-1)));
        var servicio = new SuscripcionAlRehabilitarService(suscripciones, graph, trabajo, descarte, registro);

        var asegurar = () => servicio.AsegurarAsync(conexion, "token", CancellationToken.None);

        (await asegurar.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(excepcion);
        descarte.Veces.Should().Be(1);
        graph.SuscripcionesRenovadas.Should().BeEmpty();
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("No se pudo guardar la marca de hueco")
            .And.Contain($"ConexionId={conexion.Id}")
            .And.Contain("Diagnostico=InvalidOperationException");
    }

    [Fact]
    public async Task Una_renovacion_rechazada_registra_el_codigo_del_error_y_crea_una_suscripcion()
    {
        const string suscripcionId = "sub-anterior";
        const string codigo = "Integraciones.Microsoft365.ErrorRenovacion";
        var registro = new RegistroQueCapturaTodo<SuscripcionAlRehabilitarService>();
        var graph = new Microsoft365GraphClientFalso();
        graph.ErroresRenovacion[suscripcionId] = Error.Crear(codigo, $"Falló la renovación de {Correo}.");
        var suscripciones = new SuscripcionWebhookRepositorioFalso();
        var conexion = ConexionIntegracion.CrearBuzonCompartido("cae@tenant.test", "Buzón CAE", Guid.NewGuid().ToString(), Guid.NewGuid());
        suscripciones.Agregar(new SuscripcionWebhook(conexion.Id, suscripcionId, "estado", DateTime.UtcNow.AddDays(1)));
        var servicio = new SuscripcionAlRehabilitarService(suscripciones, graph, new UnitOfWorkFalso(), new DescarteContado(), registro);

        var resultado = await servicio.AsegurarAsync(conexion, "token", CancellationToken.None);

        resultado.Valor.Creada.Should().BeTrue();
        graph.SuscripcionesRenovadas.Should().Equal([suscripcionId]);
        graph.VecesSuscrito.Should().Be(1);
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("ya no se puede renovar")
            .And.Contain($"SubscriptionId={suscripcionId}")
            .And.Contain($"ConexionId={conexion.Id}")
            .And.Contain($"CodigoError={codigo}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_compensacion_fallida_registra_la_suscripcion_sin_datos_personales(bool lanza)
    {
        const string suscripcionId = "sub-huerfana";
        var registro = new RegistroQueCapturaTodo<SuscripcionAlRehabilitarService>();
        var graph = new Microsoft365GraphClientFalso();
        if (lanza)
            graph.ExcepcionEliminacion = new InvalidOperationException($"Falló el borrado de {Correo}.");
        else
            graph.ErrorEliminacion = Error.Crear(CodigosErrorMicrosoft365.Transitorio, $"Falló el borrado de {Correo}.");

        var servicio = new SuscripcionAlRehabilitarService(
            new SuscripcionWebhookRepositorioFalso(), graph, new UnitOfWorkFalso(), new DescarteContado(), registro);

        await servicio.CompensarAsync("token", new(suscripcionId, Creada: true), false, CancellationToken.None);

        graph.SuscripcionesEliminadas.Should().Equal([suscripcionId]);
        registro.DebeEstarLimpioDeDatosPersonales(Correo);
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning).Which.Contenido
            .Should().Contain("No se pudo eliminar la suscripción huérfana")
            .And.Contain($"SubscriptionId={suscripcionId}")
            .And.Contain(lanza ? "Diagnostico=InvalidOperationException" : $"CodigoError={CodigosErrorMicrosoft365.Transitorio}");
    }

    private sealed class DescarteContado : IDescarteCambiosPendientes
    {
        public int Veces { get; private set; }

        public void DescartarCambiosPendientes() => Veces++;
    }
}
