using CaeManager.Application.Comunicaciones.Commands.VincularConversacion;
using CaeManager.Application.Comunicaciones.Matching;
using CaeManager.Application.Comunicaciones.Queries.ObtenerConversacionPorId;
using CaeManager.Application.DependencyInjection;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Infrastructure.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// Conversation Matching Engine end-to-end (Project-Hydra-Negocio/tecnico/docs/COMUNICACIONES.md § 13.2)
/// contra Postgres real: la propuesta que calcula ObtenerConversacionPorIdQuery
/// y la fusión real que ejecuta VincularConversacionCommand al confirmarla.
/// </summary>
public class VincularConversacionCommandTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly AlcanceDatosServiceFalso _alcanceDatos = new();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Propone_vincular_y_al_confirmar_fusiona_los_mensajes_en_un_hilo_mixto()
    {
        Guid clienteId, conversacionWhatsAppId, conversacionCorreoId, mensajeWhatsAppId;
        await using (var contexto = CrearContexto())
        {
            var cliente = Empresa.CrearComoCliente("Cliente Matching S.L.", "B10380194", false, null, null);
            contexto.Empresas.Add(cliente);
            await contexto.SaveChangesAsync();
            clienteId = cliente.Id;

            var conversacionCorreo = new Conversacion("Consulta sobre la próxima visita", clienteId);
            conversacionCorreo.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo, "contacto@cliente.test", "¿Cuándo viene el técnico?");
            contexto.Conversaciones.Add(conversacionCorreo);
            await contexto.SaveChangesAsync();
            conversacionCorreoId = conversacionCorreo.Id;

            var conversacionWhatsApp = Conversacion.CrearWhatsApp("+34600111222", Guid.NewGuid(), clienteId, null);
            var mensajeWhatsApp = conversacionWhatsApp.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111222", "Hola, ¿sabéis algo de la visita?");
            contexto.Conversaciones.Add(conversacionWhatsApp);
            await contexto.SaveChangesAsync();
            conversacionWhatsAppId = conversacionWhatsApp.Id;
            mensajeWhatsAppId = mensajeWhatsApp.Id;
        }

        // 1. La propuesta aparece al leer el hilo WhatsApp (misma actividad reciente que el hilo de correo).
        await using (var lectura = CrearContexto())
        {
            var handlerQuery = new ObtenerConversacionPorIdQueryHandler(
                lectura, lectura, lectura, lectura, lectura,
                ApplicationServiceCollectionExtensions.CrearLectorDocumentosLegibles(lectura, lectura, _alcanceDatos),
                lectura, lectura, _alcanceDatos, new GanssSanitizadorHtmlService(),
                new MotorCoincidenciaConversacionesService(new ConversacionRepository(lectura)), PoliticaNotaInternaPruebas.Con("GestorCae"),
                LecturaConVisibilidadPruebas.Sobre(lectura));

            var detalle = await handlerQuery.Handle(new ObtenerConversacionPorIdQuery(conversacionWhatsAppId), CancellationToken.None);

            detalle.Should().NotBeNull();
            detalle!.SugerenciaVinculacion.Should().NotBeNull();
            detalle.SugerenciaVinculacion!.ConversacionDestinoId.Should().Be(conversacionCorreoId);
            detalle.SugerenciaVinculacion.Desglose.Total.Should().Be(50);
        }

        // 2. Confirmar la propuesta funde de verdad los dos hilos.
        await using (var escritura = CrearContexto())
        {
            var resultado = await VincularAsync(escritura, conversacionWhatsAppId, conversacionCorreoId);

            resultado.EsExitoso.Should().BeTrue();
        }

        // 3. Verificación final directa contra la base de datos.
        await using (var verificacion = CrearContexto())
        {
            var mensajeMovido = await verificacion.Mensajes.FirstAsync(m => m.Id == mensajeWhatsAppId);
            mensajeMovido.ConversacionId.Should().Be(conversacionCorreoId);
            mensajeMovido.Canal.Should().Be(CanalConversacion.WhatsApp);

            var origen = await verificacion.Conversaciones.FirstAsync(c => c.Id == conversacionWhatsAppId);
            origen.Estado.Should().Be(EstadoConversacion.Cerrada);
            origen.Mensajes.Should().BeEmpty();

            var evento = await verificacion.EventosConversacion.SingleAsync(e => e.ConversacionId == conversacionCorreoId);
            evento.Tipo.Should().Be(TipoEventoConversacion.ConversacionVinculada);
            evento.ReferenciaId.Should().Be(conversacionWhatsAppId);
        }
    }

    /// <summary>
    /// El origen ya está Cerrado, así que la primera solo le quita los mensajes y le renueva la versión. La segunda carga el
    /// origen con ellos, espera a que la primera confirme y choca: no puede llevárselos a otro hilo.
    /// </summary>
    [Fact]
    public async Task Dos_vinculaciones_simultaneas_del_mismo_origen_dejan_los_mensajes_en_un_solo_destino()
    {
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente Simultáneo S.L.", "B10380194", false, null, null);
        var primerDestino = new Conversacion("Primer hilo", clienteEmpresarial.Id);
        var segundoDestino = new Conversacion("Segundo hilo", clienteEmpresarial.Id);
        var origen = Conversacion.CrearWhatsApp("+34600111333", Guid.NewGuid(), clienteEmpresarial.Id, null);
        origen.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.WhatsApp, "+34600111333", "Hola", DateTime.UtcNow.AddDays(-30));
        origen.CambiarEstado(EstadoConversacion.Cerrada).EsExitoso.Should().BeTrue();
        await using (var siembra = CrearContexto())
        {
            siembra.Add(clienteEmpresarial);
            await siembra.SaveChangesAsync();
            siembra.AddRange(primerDestino, segundoDestino, origen);
            await siembra.SaveChangesAsync();
        }

        var limite = TimeSpan.FromSeconds(30);
        var origenBloqueado = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // El segundo guardado de la primera es el que traslada los mensajes: el primero ya bloqueó el origen.
        await using var segunda = CrearContexto();
        await segunda.Database.OpenConnectionAsync();
        await using var primera = CrearContexto(new AntesDelGuardado(2, async enCurso =>
        {
            origenBloqueado.SetResult();
            await EsperarAQueLaBloqueeAsync(bloqueada: segunda, porQuien: enCurso, limite);
        }));

        var vinculacionPrimera = VincularAsync(primera, origen.Id, primerDestino.Id);
        await Task.WhenAny(origenBloqueado.Task, vinculacionPrimera).WaitAsync(limite);
        origenBloqueado.Task.IsCompletedSuccessfully.Should().BeTrue("control: la primera llega a trasladar los mensajes");
        var vinculacionSegunda = VincularAsync(segunda, origen.Id, segundoDestino.Id);

        (await vinculacionPrimera).EsExitoso.Should().BeTrue();
        // Sin el pipeline, que la convierte en el conflicto de siempre.
        var terminarSegunda = () => vinculacionSegunda;
        await terminarSegunda.Should().ThrowAsync<DbUpdateConcurrencyException>();
        await using (var repeticion = CrearContexto())
            (await VincularAsync(repeticion, origen.Id, segundoDestino.Id)).Error.Codigo.Should().Be("Conversacion.OrigenYaVinculado");
        await using var verificacion = CrearContexto();
        (await verificacion.Mensajes.SingleAsync()).ConversacionId.Should().Be(primerDestino.Id);
        (await verificacion.EventosConversacion.SingleAsync()).ConversacionId.Should().Be(primerDestino.Id);
    }

    private Task<Result> VincularAsync(CaeManagerDbContext contexto, Guid origenId, Guid destinoId) =>
        new VincularConversacionCommandHandler(
                new ConversacionRepository(contexto), new EventoConversacionRepository(contexto), _alcanceDatos,
                new TransaccionDeComando(contexto), contexto)
            .Handle(new VincularConversacionCommand(origenId, destinoId), CancellationToken.None);

    /// <summary>Las dos conexiones están abiertas: PostgreSQL dice si una espera precisamente a la otra.</summary>
    private async Task EsperarAQueLaBloqueeAsync(DbContext bloqueada, DbContext porQuien, TimeSpan limite)
    {
        var (enEspera, bloqueante) = (Conexion(bloqueada), Conexion(porQuien));
        await using var observador = CrearContexto();
        var hasta = DateTime.UtcNow + limite;
        while (!await observador.Database
            .SqlQuery<bool>($"SELECT {bloqueante} = ANY(pg_blocking_pids({enEspera})) AS \"Value\"")
            .SingleAsync())
        {
            if (DateTime.UtcNow > hasta)
                throw new TimeoutException("La segunda vinculación no esperó a la primera.");
            await Task.Delay(50);
        }

        static int Conexion(DbContext contexto) => ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;
    }

    private sealed class AntesDelGuardado(int cual, Func<DbContext, Task> accion) : SaveChangesInterceptor
    {
        private int _guardados;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (++_guardados == cual)
                await accion(eventData.Context!);
            return result;
        }
    }

    private CaeManagerDbContext CrearContexto(params IInterceptor[] ademas)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors([new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor(), .. ademas])
            .Options;

        return new CaeManagerDbContext(options, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), tenantActual);
    }
}
