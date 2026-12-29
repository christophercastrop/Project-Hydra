using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Con el mensaje ya aceptado, que el circuito se cierre, cambie de cuenta o cambie de Tenant no sale como error ni pasa
/// inadvertido, y lo accesorio no se queda con el plazo del registro ni confirma un mensaje que no es.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    /// <summary>La comprobación previa no lo ve: la cuenta cambia con el guardado ya en marcha.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_el_circuito_pasa_a_otra_cuenta_durante_el_guardado_el_mensaje_consta_y_queda_una_traza(string via)
    {
        var cuenta = new CuentaDelCircuito();
        await using var circuito = await AbrirAsync(via, new AlGuardarLoAceptado(ProveedorDe(via), (_, _) => cuenta.CambiarAsync()));

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios => servicios.AddSingleton<ICurrentUserService>(cuenta)))
            .EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        _trazas.Errores.Should().ContainSingle().Which.Should()
            .Contain("consta en la conversación").And.Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
    }

    /// <summary>Al cerrar la pestaña se libera el contexto del circuito, y ninguna lectura posterior funciona.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_el_circuito_se_cierra_al_aceptarse_el_mensaje_no_sale_como_error_y_queda_una_traza(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).AlAceptar = () => circuito.DisposeAsync().AsTask();
        var peticion = via == Correo ? new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf")]) : Peticion(via);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno");

        (await EnviarAceptadoAsync(peticion, circuito, servicios => servicios.AddSingleton<IFileStorageService>(almacen)))
            .EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        ProveedorDe(via).Aceptados.Should().Be(1);
        _trazas.Errores.Should().Contain(t =>
            t.Contains("no se pudo registrar localmente") && t.Contains("Requiere reconciliación manual") && t.Contains(_hiloId.ToString()));
        _trazas.Todas.Should().NotContain(t => t.Contains(Destinatario) || t.Contains(Texto) || t.Contains("uno.pdf"));
        almacen.Eliminados.Should().Be(0);
        if (via == Correo)
            _trazas.Errores.Should().Contain(t => t.Contains("se conservan sus 1 archivos"));
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado
                .Should().Be(EstadoPropuestaRecordatorio.Aprobada, "el recordatorio ya salió: no se vuelve a proponer");
    }

    /// <summary>Con el último choque llega otro mensaje con fecha posterior: es la que queda.</summary>
    [Fact]
    public async Task Si_todos_los_guardados_chocan_la_fecha_del_ultimo_mensaje_no_retrocede()
    {
        var posterior = DateTime.UtcNow.AddHours(1);
        var choques = new ChocaSiempre(ProveedorDe(Correo), async ejecutivo =>
        {
            await AsignarDesdeOtroCircuitoAsync(ejecutivo);
            await using var entrada = CrearContexto(_tenant);
            var hilo = await entrada.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId);
            hilo.AgregarMensaje(DireccionMensaje.Entrante, hilo.Canal, Destinatario, "Gracias", posterior);
            await entrada.SaveChangesAsync();
        });
        await using var circuito = await AbrirAsync(Correo, choques);

        (await EnviarAceptadoAsync(Peticion(Correo), circuito)).EsExitoso.Should().BeTrue();

        choques.Guardados.Should().Be(4, "control del instrumento: el mensaje se guardó sin la fila de la conversación");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).FechaUltimoMensajeUtc.Should().Be(posterior);
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_no_se_puede_adelantar_la_fecha_del_ultimo_mensaje_el_mensaje_consta_y_queda_una_traza(string via)
    {
        await using var circuito = await AbrirAsync(via, new ChocaSiempre(ProveedorDe(via), AsignarDesdeOtroCircuitoAsync));

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios =>
            ConAviso(servicios, circuito).AlAdelantarLaFecha =
                () => throw new InvalidOperationException($"No se pudo actualizar la conversación de {Destinatario}.")))
            .EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        _trazas.Errores.Should().ContainSingle().Which.Should()
            .Contain("la fecha de su último mensaje").And.Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
        _trazas.Todas.Should().NotContain(t => t.Contains(Destinatario));
    }

    /// <summary>Quien tenía cargada la conversación guardaría la fecha anterior con el resto de la fila.</summary>
    [Fact]
    public async Task Adelantar_la_fecha_del_ultimo_mensaje_hace_chocar_a_quien_tenia_la_anterior_y_nunca_la_atrasa()
    {
        await (await AbrirAsync(Correo)).DisposeAsync();
        await using var anterior = CrearContexto(_tenant);
        var hilo = await anterior.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        var posterior = DateTime.UtcNow.AddHours(1);

        await using (var otro = CrearContexto(_tenant))
        {
            var repositorio = new ConversacionRepository(otro);
            await repositorio.AdelantarFechaUltimoMensajeAsync(_hiloId, posterior);
            await repositorio.AdelantarFechaUltimoMensajeAsync(_hiloId, posterior.AddMinutes(-30));
        }

        hilo.Asignar(Guid.NewGuid());
        await anterior.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using (var ajeno = CrearContexto(Guid.NewGuid()))
            await new ConversacionRepository(ajeno).AdelantarFechaUltimoMensajeAsync(_hiloId, posterior.AddHours(1));
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).FechaUltimoMensajeUtc
            .Should().Be(posterior, "ni una fecha menor ni el circuito de otro Tenant la cambian");
    }

    /// <summary>La cuenta es la misma, así que solo el Tenant dice que el segundo archivo iría a otro sitio.</summary>
    [Fact]
    public async Task Si_el_circuito_pasa_a_otro_Tenant_con_la_misma_cuenta_no_se_almacenan_mas_adjuntos()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await (await AbrirAsync(Correo)).DisposeAsync();
        await using var circuito = CrearContexto(tenant);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno") { AlGuardar = () => PasarAOtroTenantAsync(tenant) };

        (await EnviarAceptadoAsync(new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf("dos.pdf")]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen))).EsExitoso.Should().BeTrue();

        almacen.Guardados.Should().Equal(["uno.pdf"], "el segundo se guardaría en el otro Tenant");
        almacen.Eliminados.Should().Be(0);
        _trazas.Errores.Should().Contain(t => t.Contains("1 de sus adjuntos no se almacenaron"))
            .And.Contain(t => t.Contains("se conservan sus 1 archivos"));
    }

    /// <summary>El almacén busca en el Tenant del circuito y no avisa si no encuentra el archivo: el borrado parecería hecho.</summary>
    [Fact]
    public async Task Si_el_circuito_pasa_a_otro_Tenant_al_borrar_los_archivos_no_se_dan_por_borrados()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await (await AbrirAsync(Correo)).DisposeAsync();
        await using var circuito = CrearContexto(
            tenant, [new FallaElRegistro(ProveedorDe(Correo), veces: int.MaxValue, estadoSql: "23503")], []);
        var almacen = new AlmacenQueFalla(_tenant, "ninguno") { AlEliminar = () => PasarAOtroTenantAsync(tenant) };

        (await EnviarAceptadoAsync(new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf("dos.pdf")]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen))).EsExitoso.Should().BeTrue();

        almacen.Eliminados.Should().Be(1, "el segundo ya se buscaría en el otro Tenant");
        _trazas.Errores.Should().Contain(t =>
            t.Contains("el borrado de 2 archivos") && t.Contains("Requiere reconciliación manual") && t.Contains(_hiloId.ToString()));
    }

    /// <summary>La búsqueda no contesta nunca: solo termina cuando se le acaba el plazo que recibe.</summary>
    [Fact]
    public async Task Migrar_registra_el_correo_aunque_identificar_al_destinatario_no_termine()
    {
        await using var circuito = await AbrirAsync(Migracion);

        (await EnviarAceptadoAsync(Peticion(Migracion), circuito,
            servicios => servicios.AddSingleton<IResolucionParticipanteConversacionService, ResolucionQueNoTermina>())).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == _hiloId)).TipoOrigen
            .Should().Be(TipoParticipanteOrigen.Desconocido);
        _trazas.Errores.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WhatsApp, DireccionMensaje.Entrante, CanalConversacion.WhatsApp)]
    [InlineData(WhatsApp, DireccionMensaje.Saliente, CanalConversacion.Correo)]
    [InlineData(Correo, DireccionMensaje.Entrante, CanalConversacion.Correo)]
    [InlineData(Correo, DireccionMensaje.Saliente, CanalConversacion.WhatsApp)]
    public async Task El_identificador_local_en_un_mensaje_de_otra_direccion_o_canal_no_da_por_registrado_el_enviado(
        string via, DireccionMensaje direccion, CanalConversacion canal)
    {
        var ocupado = false;
        await using var circuito = await AbrirAsync(via, new AlGuardarLoAceptado(ProveedorDe(via), async (contexto, _) =>
        {
            if (ocupado)
                return;
            ocupado = true;
            var id = contexto.ChangeTracker.Entries<Mensaje>().Single(e => e.Entity.CuerpoHtml == Texto).Entity.Id;
            await using var otro = CrearContexto(_tenant);
            var hilo = await otro.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _otroHiloId);
            hilo.AgregarMensaje(direccion, canal, "+34600000000", "Otro mensaje", DateTime.UtcNow.AddHours(-40), mensajeId: id);
            await otro.SaveChangesAsync();
            throw new DbUpdateException("Se cortó la conexión.");
        }));

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        ocupado.Should().BeTrue("control del instrumento");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("Requiere reconciliación manual").And.Contain(_hiloId.ToString());
    }

    /// <summary>El guardado que se confirma tarde queda en la conversación de destino: es el mismo mensaje y no se repite.</summary>
    [Theory]
    [InlineData(WhatsApp)]
    [InlineData(Migracion)]
    public async Task Un_mensaje_confirmado_tarde_y_trasladado_a_otra_conversacion_consta(string via)
    {
        var tardio = new ConfirmacionTardia(ProveedorDe(via), () => CrearContexto(_tenant), alGuardarOtraVez: false);
        await using var circuito = await AbrirAsync(via, tardio);

        (await EnviarAceptadoAsync(Peticion(via), circuito, servicios => ConAviso(servicios, circuito).AlReleer = async () =>
        {
            if (tardio.Confirmado)
                return;
            await tardio.ConfirmarAsync();
            await using var otro = CrearContexto(_tenant);
            (await EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarAsync(
                new VincularConversacionCommand(_hiloId, _otroHiloId), otro, Cartera)).EsExitoso.Should().BeTrue();
        })).EsExitoso.Should().BeTrue();

        tardio.Confirmado.Should().BeTrue("control del instrumento");
        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.SingleAsync(m => m.CuerpoHtml == Texto)).ConversacionId.Should().Be(_otroHiloId);
        _trazas.Errores.Should().BeEmpty("el mensaje consta: no hay nada que reconciliar");
    }

    private static Task PasarAOtroTenantAsync(TenantActualAmbiental tenant)
    {
        tenant.TenantId = Guid.NewGuid();
        return Task.CompletedTask;
    }

    /// <summary>Algo que pasa con cada guardado posterior a la aceptación ya en marcha.</summary>
    private sealed class AlGuardarLoAceptado(Proveedor proveedor, Func<DbContext, CancellationToken, Task> aviso) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados > 0)
                await aviso(eventData.Context!, cancellationToken);
            return result;
        }
    }

    private sealed class ResolucionQueNoTermina : IResolucionParticipanteConversacionService
    {
        public async Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverAsync(
            string email, Guid? clienteId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return default;
        }
    }
}
