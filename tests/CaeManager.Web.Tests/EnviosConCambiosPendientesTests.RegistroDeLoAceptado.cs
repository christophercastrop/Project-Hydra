using System.Collections.Concurrent;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Comunicaciones.Commands.ResponderConversacion;
using CaeManager.Application.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>
/// Con el mensaje ya aceptado por el proveedor, nada de lo que falle al registrarlo hace que deje de constar ni devuelve un
/// error que invite a repetirlo.
/// </summary>
public partial class EnviosConCambiosPendientesTests
{
    private const string Destinatario = "contacto@ejemplo.es";
    private readonly TrazasRecogidas _trazas = new();

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Un_mensaje_aceptado_consta_una_vez_aunque_otra_persona_guarde_la_conversacion_entre_medias(string via)
    {
        await using var circuito = await AbrirAsync(via);
        var ejecutivo = Guid.NewGuid();
        ProveedorDe(via).AlAceptar = () => AsignarDesdeOtroCircuitoAsync(ejecutivo);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        ProveedorDe(via).Aceptados.Should().Be(1);
        await using var lectura = CrearContexto(_tenant);
        var mensaje = await lectura.Mensajes.SingleAsync(m => m.ConversacionId == _hiloId && m.Direccion == DireccionMensaje.Saliente);
        mensaje.CuerpoHtml.Should().Be(Texto);
        mensaje.OrigenContenido.Should().Be(via == CorreoDeVega ? OrigenContenidoMensaje.VegaRevisada : OrigenContenidoMensaje.Persona);
        mensaje.MensajeExternoId.Should().Be(via switch { WhatsApp => "wamid.enviado", Migracion => "borrador-1", _ => null });
        if (via == WhatsApp)
            mensaje.EstadoEntrega.Should().Be(EstadoEntregaMensaje.Enviado);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == _hiloId)).Should().Be(via == Migracion ? 1 : 0);
        var hilo = await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        hilo.EjecutivoAsignadoId.Should().Be(ejecutivo, "el registro no pisa lo que guardó la otra persona");
        hilo.FechaUltimoMensajeUtc.Should().Be(mensaje.FechaUtc);
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Un_mensaje_aceptado_consta_aunque_la_persona_salga_de_la_pantalla_al_aceptarse(string via)
    {
        await using var circuito = await AbrirAsync(via);
        using var corte = new CancellationTokenSource();
        ProveedorDe(via).AlAceptar = () =>
        {
            corte.Cancel();
            return Task.CompletedTask;
        };

        (await EnviarAceptadoAsync(Peticion(via), circuito, cancellationToken: corte.Token)).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
    }

    /// <summary>Choca además el primer guardado: los archivos se almacenan una vez y se vuelven a adjuntar al reintentar.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_adjunto_que_no_se_puede_guardar_no_pierde_el_mensaje_ni_los_demas_adjuntos(bool conChoque)
    {
        await using var circuito = await AbrirAsync(Correo);
        var almacen = new AlmacenQueFalla(_tenant, "nombre-que-falla.pdf");
        if (conChoque)
            ProveedorDe(Correo).AlAceptar = () => AsignarDesdeOtroCircuitoAsync(Guid.NewGuid());


        var resultado = await EnviarAceptadoAsync(
            new ResponderConversacionCommand(_hiloId, Texto, await VersionAsync(), [Pdf("uno.pdf"), Pdf("nombre-que-falla.pdf"), Pdf("tres.pdf")]), circuito,
            servicios => servicios.AddSingleton<IFileStorageService>(almacen));

        resultado.EsExitoso.Should().BeTrue();
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.AdjuntosMensaje.OrderBy(a => a.NombreArchivo).Select(a => a.ArchivoUrl).ToListAsync())
            .Should().Equal($"{_tenant:N}/tres.pdf", $"{_tenant:N}/uno.pdf");
        almacen.Guardados.Should().Equal("uno.pdf", "tres.pdf");
        almacen.Eliminados.Should().Be(0);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("adjunto número 2").And.NotContain("nombre-que-falla");
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Un_mensaje_aceptado_consta_aunque_falle_el_primer_guardado(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: 1);
        await using var circuito = await AbrirAsync(via, guardado);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        guardado.Intentos.Should().Be(2);
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_no_se_puede_registrar_tras_tres_intentos_no_devuelve_error_y_queda_una_traza_sin_datos_personales(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: int.MaxValue);
        await using var circuito = await AbrirAsync(via, guardado);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue("repetirlo lo enviaría otra vez");

        guardado.Intentos.Should().Be(3);
        circuito.ChangeTracker.HasChanges().Should().BeFalse();
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain(_hiloId.ToString()).And.Contain("Requiere reconciliación manual");
        _trazas.Todas.Should().NotContain(t => t.Contains(Destinatario) || t.Contains(Texto) || t.Contains("+34600000000"));
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(0);
        if (via == Recordatorio)
            (await lectura.PropuestasRecordatorioConversacion.SingleAsync()).Estado
                .Should().Be(EstadoPropuestaRecordatorio.Aprobada, "el recordatorio ya salió: no se vuelve a proponer");
    }

    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_el_guardado_se_confirma_y_falla_despues_el_mensaje_no_se_duplica(string via)
    {
        var guardado = new FallaElRegistro(ProveedorDe(via), veces: 1, yaConfirmado: true);
        await using var circuito = await AbrirAsync(via, guardado);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        guardado.Fallos.Should().Be(1, "control del instrumento: el error salió con el mensaje ya guardado");
        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == _hiloId)).Should().Be(via == Migracion ? 1 : 0);
        _trazas.Errores.Should().BeEmpty("el mensaje consta: no hay nada que reconciliar");
    }

    [Fact]
    public async Task Migrar_registra_el_correo_aunque_no_se_pueda_identificar_al_destinatario()
    {
        await using var circuito = await AbrirAsync(Migracion);

        (await EnviarAceptadoAsync(Peticion(Migracion), circuito,
            servicios => servicios.AddSingleton<IResolucionParticipanteConversacionService, ResolucionQueFalla>())).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await SalientesAsync(lectura)).Should().Be(1);
        (await lectura.ParticipantesConversacion.SingleAsync(p => p.ConversacionId == _hiloId)).TipoOrigen
            .Should().Be(TipoParticipanteOrigen.Desconocido);
    }

    /// <summary>
    /// La vinculación simultánea mueve los mensajes que ya había; el que estaba saliendo se registra donde están ahora. Solo una
    /// conversación de WhatsApp puede vincularse a otra.
    /// </summary>
    [Theory]
    [InlineData(WhatsApp)]
    [InlineData(Migracion)]
    public async Task Si_la_conversacion_se_vincula_a_otra_entre_medias_el_mensaje_queda_en_la_de_destino(string via)
    {
        await using var circuito = await AbrirAsync(via);
        ProveedorDe(via).AlAceptar = () => VincularAsync(_hiloId, _otroHiloId);

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        await SoloConstaEnAsync(_otroHiloId);
        await using var lectura = CrearContexto(_tenant);
        (await lectura.ParticipantesConversacion.CountAsync(p => p.ConversacionId == _otroHiloId)).Should().Be(via == Migracion ? 1 : 0);
        _trazas.Todas.Should().NotContain(t => t.Contains("se vinculó a otra"));
    }

    /// <summary>La relectura usa el Tenant del circuito: si ya no es el propietario de la conversación, no se escribe en ninguno.</summary>
    [Theory]
    [MemberData(nameof(Vias))]
    public async Task Si_la_conversacion_ya_no_se_ve_desde_el_circuito_no_se_escribe_en_otro_Tenant(string via)
    {
        var tenant = new TenantActualAmbiental { TenantId = _tenant };
        await (await AbrirAsync(via)).DisposeAsync();
        await using var circuito = CrearContexto(tenant);
        ProveedorDe(via).AlAceptar = () =>
        {
            tenant.TenantId = Guid.NewGuid();
            return Task.CompletedTask;
        };

        (await EnviarAceptadoAsync(Peticion(via), circuito)).EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto(_tenant);
        (await lectura.Mensajes.IgnoreQueryFilters().CountAsync(m => m.Direccion == DireccionMensaje.Saliente)).Should().Be(0);
        _trazas.Errores.Should().ContainSingle().Which.Should().Contain("Requiere reconciliación manual");
    }

    private async Task AsignarDesdeOtroCircuitoAsync(Guid ejecutivo)
    {
        await using var otro = CrearContexto(_tenant);
        (await otro.Conversaciones.SingleAsync(c => c.Id == _hiloId)).Asignar(ejecutivo);
        await otro.SaveChangesAsync();
    }

    private Task<Result> EnviarAceptadoAsync(
        ICommandBase comando, CaeManagerDbContext circuito, Action<IServiceCollection>? ademas = null, CancellationToken cancellationToken = default) =>
        EscriturasTrasReasignarElHiloEnOtroCircuitoTests.EnviarPeticionAsync((IBaseRequest)comando, circuito, Cartera, ademas: servicios =>
        {
            servicios.AddSingleton(_graph);
            servicios.AddSingleton(_meta);
            servicios.AddSingleton<ILoggerProvider>(_trazas);
            // La real: el último intento bloquea la conversación, y eso solo vale dentro de una transacción de verdad.
            servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(circuito));
            ademas?.Invoke(servicios);
        }, cancellationToken: cancellationToken);

    /// <summary>Falla los guardados posteriores a la aceptación, antes de escribir o con lo escrito ya confirmado.</summary>
    private sealed class FallaElRegistro(Proveedor proveedor, int veces, bool yaConfirmado = false, string? estadoSql = null)
        : SaveChangesInterceptor
    {
        public int Intentos { get; private set; }

        public int Fallos { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados > 0)
            {
                Intentos++;
                if (!yaConfirmado)
                    Fallar();
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (proveedor.Aceptados > 0 && yaConfirmado)
                Fallar();
            return ValueTask.FromResult(result);
        }

        private void Fallar()
        {
            if (Fallos >= veces)
                return;
            Fallos++;
            throw new DbUpdateException(
                $"No se pudo guardar el mensaje de {Destinatario}.", estadoSql is null ? null : new RechazoDeLaBase(estadoSql));
        }
    }

    private sealed class AlmacenQueFalla(Guid tenant, string nombre) : IFileStorageService
    {
        public List<string> Guardados { get; } = [];

        public int Eliminados { get; private set; }

        public bool FallaAlEliminar { get; init; }

        /// <summary>Lo que pasa mientras se almacena un archivo.</summary>
        public Func<Task>? AlGuardar { get; init; }

        /// <summary>Lo que pasa mientras se borra un archivo.</summary>
        public Func<Task>? AlEliminar { get; init; }

        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            GuardarApuntandoAsync(contenido, nombreArchivoOriginal, (_, _) => Task.CompletedTask, cancellationToken);

        /// <summary>Como el real, entrega la clave antes de que el archivo exista.</summary>
        public async Task<string> GuardarApuntandoAsync(
            Stream contenido, string nombreArchivoOriginal, Func<string, CancellationToken, Task> antesDeEscribir,
            CancellationToken cancellationToken = default)
        {
            var clave = $"{tenant:N}/{nombreArchivoOriginal}";
            await antesDeEscribir(clave, cancellationToken);
            if (nombreArchivoOriginal == nombre)
                throw new IOException($"No se pudo guardar {nombre}.");
            if (AlGuardar is not null)
                await AlGuardar();
            Guardados.Add(nombreArchivoOriginal);
            return clave;
        }

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task EliminarAsync(string identificador, CancellationToken cancellationToken = default)
        {
            Eliminados++;
            if (FallaAlEliminar)
                throw new IOException($"No se pudo borrar {identificador}.");
            if (AlEliminar is not null)
                await AlEliminar();
        }
    }

    private sealed class ResolucionQueFalla : IResolucionParticipanteConversacionService
    {
        public Task<(TipoParticipanteOrigen TipoOrigen, Guid? EntidadRelacionadaId)> ResolverAsync(
            string email, Guid? clienteId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException($"No se pudo resolver {email}.");
    }

    private sealed class TrazasRecogidas : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<(LogLevel Nivel, string Texto)> _entradas = new();

        public IReadOnlyList<string> Todas => [.. _entradas.Select(e => e.Texto)];

        public IReadOnlyList<string> Errores => [.. _entradas.Where(e => e.Nivel >= LogLevel.Error).Select(e => e.Texto)];

        /// <summary>Solo las de la aplicación: las del marco no son de lo que aquí se prueba.</summary>
        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("CaeManager.", StringComparison.Ordinal) ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entradas.Enqueue((logLevel, formatter(state, exception) + exception));

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Dispose() { }
    }
}