using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Documentos.Acreditacion;
using CaeManager.Application.Visitas.AltaDeVisita;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Commands.CrearVisita;
using CaeManager.Application.Visitas.PaqueteDocumental;
using CaeManager.Application.Visitas.Queries.ConvieneComprobarPaqueteDeVisita;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Visitas;

/// <summary>
/// De una sugerencia nace como mucho una Visita: con dos formularios abiertos sobre la misma, uno detrás de otro, y con dos peticiones a
/// la vez, sobre PostgreSQL. <c>asignando</c> es el camino de la pantalla (bajo el candado de altas del Tenant); sin él, el guardado
/// simple, donde solo la clave primaria separa a las dos.
/// </summary>
public class UnaVisitaPorSugerenciaTests : IAsyncLifetime
{
    private const string YaCreada = "Visita.YaCreadaDesdeLaSugerencia";

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly PaquetesContados _paquetes = new();
    private Guid _centroId;
    private Guid _trabajadorId;
    private Guid _sugerenciaId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Cliente Una Visita S.L.", "B10380194", false, null, null);
        var empresa = new Empresa("Empresa Una Visita S.L.", "B10380186");
        contexto.Empresas.AddRange(cliente, empresa);
        await contexto.SaveChangesAsync();
        var centro = new Centro(cliente.Id, empresa.Id, "Centro Una Visita");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "12345678Z");
        var conversacion = new Conversacion("Solicitud de visita", cliente.Id);
        contexto.AddRange(centro, trabajador, conversacion);
        await contexto.SaveChangesAsync();
        var mensaje = conversacion.AgregarMensaje(
            DireccionMensaje.Entrante, CanalConversacion.Correo, "obra@ejemplo.com", "Necesitamos una visita mañana");
        var sugerencia = new SugerenciaVisitaCorreo(mensaje.Id, centro.Id, Manana, null, "Pide visita mañana", 90, 90, 90);
        contexto.Add(sugerencia);
        await contexto.SaveChangesAsync();
        (_centroId, _trabajadorId, _sugerenciaId) = (centro.Id, trabajador.Id, sugerencia.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    private static DateOnly Manana => DiaDeNegocio.Hoy().AddDays(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_dos_formularios_abiertos_el_segundo_no_crea_otra(bool asignando)
    {
        await using var primero = CrearContexto();
        await using var segundo = CrearContexto();
        // Los dos circuitos la cargaron pendiente antes de que nadie guardara.
        (await new SugerenciaVisitaCorreoRepository(segundo).ObtenerPorIdAsync(_sugerenciaId))!.Resuelta.Should().BeFalse();

        var creada = await CrearAsync(primero, asignando);
        var repetida = await CrearAsync(segundo, asignando);

        creada.EsExitoso.Should().BeTrue(creada.EsFallido ? creada.Error.Codigo : "");
        await ComprobarUnaSolaAsync([creada, repetida]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_dos_peticiones_a_la_vez_solo_se_crea_una(bool asignando)
    {
        // Sin el candado, las dos llegan al guardado con todo comprobado; con él, la segunda espera dentro a la primera.
        var cita = new Cita(asignando ? 1 : 2);
        await using var primero = CrearContexto(cita);
        await using var segundo = CrearContexto(cita);

        var resultados = await Task.WhenAll(
            Task.Run(() => CrearAsync(primero, asignando)), Task.Run(() => CrearAsync(segundo, asignando)));

        await ComprobarUnaSolaAsync(resultados);
        foreach (var circuito in new[] { primero, segundo })
            (await circuito.SaveChangesAsync()).Should().Be(0, "el alta rechazada no deja nada pendiente en su circuito");
    }

    [Fact]
    public async Task Descartada_y_confirmada_desde_otro_formulario_crea_una_sola()
    {
        await using (var contexto = CrearContexto())
        {
            (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resolver(ResolucionSugerencia.Descartada);
            await contexto.SaveChangesAsync();
        }
        await using var primero = CrearContexto();
        await using var segundo = CrearContexto();

        await ComprobarUnaSolaAsync([await CrearAsync(primero, asignando: true), await CrearAsync(segundo, asignando: true)]);
    }

    /// <summary>Las Visitas anteriores a esta regla no comparten Id con su sugerencia: tampoco se crea otra.</summary>
    [Fact]
    public async Task Confirmada_antes_de_que_compartieran_Id_tampoco_crea_otra()
    {
        await using (var contexto = CrearContexto())
        {
            (await contexto.SugerenciasVisitaCorreo.SingleAsync()).Resolver(ResolucionSugerencia.Confirmada);
            await contexto.SaveChangesAsync();
        }
        await using var circuito = CrearContexto();

        (await CrearAsync(circuito, asignando: true)).Error.Codigo.Should().Be(YaCreada);

        await using var lectura = CrearContexto();
        (await lectura.Visitas.CountAsync()).Should().Be(0);
    }

    /// <summary>La base confirma y la respuesta se pierde: EF repite, encuentra la suya y se responde como creada, con un solo paquete.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Si_se_guarda_y_se_pierde_la_respuesta_el_reintento_responde_la_propia(bool asignando)
    {
        var corte = new Corte(antesDeConfirmar: false);
        await using var circuito = CrearConReintentos(corte);

        var resultado = await CrearAsync(circuito, asignando);

        corte.Cortes.Should().Be(1);
        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : "");
        _paquetes.Enviados.Should().Be(1);
        await using var lectura = CrearContexto();
        (await lectura.Visitas.CountAsync()).Should().Be(1);
    }

    /// <summary>La pantalla pide comprobar el paquete mientras no conste en el hilo de la Visita.</summary>
    [Fact]
    public async Task El_paquete_se_da_por_enviado_solo_cuando_consta_en_el_hilo()
    {
        await using var contexto = CrearContexto();
        var visitaId = (await CrearAsync(contexto, asignando: true)).Valor;
        Task<bool> ConvieneComprobarAsync() => new ConvieneComprobarPaqueteDeVisitaQueryHandler(
                new EstadoDelEnvioDeVisita(contexto, contexto, contexto), new AlcanceDatosServiceFalso())
            .Handle(new ConvieneComprobarPaqueteDeVisitaQuery(visitaId), CancellationToken.None);

        (await ConvieneComprobarAsync()).Should().BeTrue();

        (await contexto.Conversaciones.SingleAsync()).AgregarMensaje(
            DireccionMensaje.Saliente, CanalConversacion.Correo, RemitentesSinEnvioReal.PaqueteAutomatico, "<p>Adjuntamos la documentación</p>");
        await contexto.SaveChangesAsync();
        (await ConvieneComprobarAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Si_el_intento_se_deshace_y_otra_persona_la_crea_el_reintento_no_la_da_por_propia()
    {
        Result<Guid>? deOtra = null;
        var corte = new Corte(antesDeConfirmar: true, async () =>
        {
            await using var otro = CrearContexto();
            deOtra = await CrearAsync(otro, asignando: true);
        });
        await using var circuito = CrearConReintentos(corte);

        var resultado = await CrearAsync(circuito, asignando: true);

        corte.Cortes.Should().Be(1);
        await ComprobarUnaSolaAsync([resultado, deOtra!]);
        (await circuito.SaveChangesAsync()).Should().Be(0);
    }

    private async Task ComprobarUnaSolaAsync(IReadOnlyList<Result<Guid>> resultados)
    {
        await using var lectura = CrearContexto();
        var visita = (await lectura.Visitas.ToListAsync()).Should().ContainSingle().Which;
        resultados.Where(r => r.EsExitoso).Should().ContainSingle().Which.Valor.Should().Be(visita.Id);
        resultados.Where(r => r.EsFallido).Should().ContainSingle().Which.Error.Codigo.Should().Be(YaCreada);
        visita.Id.Should().Be(_sugerenciaId, "el segundo formulario la encuentra por la sugerencia");
        (await lectura.VisitasTrabajadores.CountAsync()).Should().Be(1);
        _paquetes.Enviados.Should().Be(1, "el paquete documental sale una vez");
    }

    private Task<Result<Guid>> CrearAsync(CaeManagerDbContext contexto, bool asignando)
    {
        var alcance = new AlcanceDatosServiceFalso();
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var handler = new CrearVisitaCommandHandler(
            new VisitaRepository(contexto), new VisitaTrabajadorRepository(contexto), contexto, contexto, contexto,
            new SugerenciaVisitaCorreoRepository(contexto), contexto, _paquetes, new SinEvaluar(), new CurrentUserServiceFalso(),
            new SinPublicar(), contexto, NullLogger<CrearVisitaCommandHandler>.Instance, alcance, new ConversacionRepository(contexto), contexto,
            altaConAsignaciones: new AltaDeVisitaConAsignaciones(
                new PlanSinNada(), new ConAutoridad(), new AsignacionRepository(contexto), new GestionRepository(contexto), new SinAcreditaciones(),
                new SerializacionAltasAcreditacionEmpresa(contexto, new TransaccionDeComando(contexto), tenantActual),
                new InvalidadorAlcanceInerte(), contexto, new VisitaRepository(contexto)));
        return handler.Handle(
            new CrearVisitaCommand(_centroId, Manana, Manana, [_trabajadorId], null, _sugerenciaId, AsignarYCrearGestiones: asignando),
            CancellationToken.None);
    }

    private CaeManagerDbContext CrearContexto(params IInterceptor[] interceptores) => CrearContexto(reintenta: false, interceptores);

    private CaeManagerDbContext CrearConReintentos(IInterceptor corte) => CrearContexto(reintenta: true, corte);

    private CaeManagerDbContext CrearContexto(bool reintenta, params IInterceptor[] interceptores)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql =>
            {
                npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (reintenta)
                    npgsql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(50), null);
            })
            .AddInterceptors([new TenantSelladoInterceptor(tenantActual), .. interceptores])
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>Nadie guarda hasta que han llegado al guardado todos los esperados.</summary>
    private sealed class Cita(int esperados) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _llegados;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _llegados) >= esperados)
                _todos.TrySetResult();
            await _todos.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    /// <summary>
    /// Falla una vez al confirmar, con un error que se reintenta: antes, y el intento se deshace, o después, y ya está guardado.
    /// <paramref name="entreIntentos"/> corre justo antes del segundo.
    /// </summary>
    private sealed class Corte(bool antesDeConfirmar, Func<Task>? entreIntentos = null) : DbTransactionInterceptor
    {
        private bool _pendiente;
        public int Cortes { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!antesDeConfirmar || Cortes > 0)
                return new(result);
            Cortes++;
            _pendiente = true;
            throw new TimeoutException("Corte antes de confirmar.");
        }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (antesDeConfirmar || Cortes > 0)
                return Task.CompletedTask;
            Cortes++;
            throw new TimeoutException("Corte después de confirmar.");
        }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (_pendiente)
            {
                _pendiente = false;
                if (entreIntentos is not null)
                    await entreIntentos();
            }
            return result;
        }
    }

    private sealed class PaquetesContados : IPaqueteDocumentalVisitaService
    {
        private int _enviados;
        public int Enviados => _enviados;

        public Task GenerarYEnviarAsync(Guid visitaId, DestinoPaqueteVisita destino, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _enviados);
            return Task.CompletedTask;
        }

        public Task<string?> MotivoParaNoUsarDestinoAsync(DestinoPaqueteVisita destino, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<PaqueteDocumentalZip?> ConstruirAsync(Guid visitaId, bool conIndiceDeNoIncluidos = false,
            Func<CaeManager.Application.Documentos.PaqueteDocumental.RevisionFirmas, Task<bool>>? confirmarFirmasAsync = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<PaqueteDocumentalZip?>(null);

        public Task<LoQueNoViaja> LoQueNoViajaraAsync(Guid visitaId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LoQueNoViaja([], [], [], []));
    }

    private sealed class SinEvaluar : IEvaluadorExpedienteVisitaService
    {
        public Task<bool> EvaluarAsync(Guid visitaId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task EvaluarPorDocumentoAsync(Guid documentoId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SinPublicar : IPublisher
    {
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }

    private sealed class PlanSinNada : IPlanAltaVisitaService
    {
        public Task<PlanAltaVisitaDto> CalcularAsync(
            Guid centroId, DateOnly fechaFin, DateOnly hoy, IReadOnlyCollection<Guid> trabajadorIds, CancellationToken cancellationToken) =>
            Task.FromResult(PlanAltaVisitaDto.Vacio);
    }

    private sealed class ConAutoridad : IAutoridadAsignacionesService
    {
        public Task<bool> PuedeModificarAsignacionesDelCentroAsync(Guid centroId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyList<Guid>> FiltrarCentrosConAutoridadAsync(IReadOnlyList<Guid> centroIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(centroIds);
        public Task<IReadOnlyList<Guid>> FiltrarTrabajadoresConAutoridadAsync(IReadOnlyList<Guid> trabajadorIds, CancellationToken cancellationToken = default) =>
            Task.FromResult(trabajadorIds);
    }

    private sealed class SinAcreditaciones : IAltaAcreditacionesPlataformaService
    {
        public Task<int> AgregarPendientesAsync(AltasConAcreditacion altas, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
