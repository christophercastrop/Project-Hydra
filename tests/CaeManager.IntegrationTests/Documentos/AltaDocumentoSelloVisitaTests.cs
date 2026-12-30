using System.Data.Common;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.CrearDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Visitas.Antelacion;
using CaeManager.Application.Visitas.Eventos;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Documentos;

public class AltaDocumentoSelloVisitaTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly TenantActualAmbiental _tenant = new() { TenantId = Guid.NewGuid() };
    private readonly Reloj _reloj = new();
    private readonly List<Guid> _publicaciones = [];

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador, false, false)]
    [InlineData(AmbitoAplicacion.Trabajador, true, false)]
    [InlineData(AmbitoAplicacion.Trabajador, true, true)]
    [InlineData(AmbitoAplicacion.Empresa, false, false)]
    [InlineData(AmbitoAplicacion.Empresa, true, false)]
    [InlineData(AmbitoAplicacion.Empresa, true, true)]
    public async Task El_ultimo_documento_sella_la_visita_una_sola_vez_tras_confirmar(
        AmbitoAplicacion ambito, bool perderRespuesta, bool fallarAntesDelPrimerCommit)
    {
        var orden = await PrepararVisitaAsync(ambito);
        var corte = perderRespuesta ? new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: fallarAntesDelPrimerCommit) : null;
        await using var escritura = Contexto(corte);
        await using var lectura = Contexto();
        using var servicios = Suscriptores(escritura, lectura);
        var handler = CrearHandler(escritura, new Mediator(servicios));
        var horaDelAlta = _reloj.GetUtcNow().UtcDateTime;

        var resultado = await handler.Handle(orden, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        if (corte is not null)
        {
            corte.Provocada.Should().BeTrue();
            corte.IntentosDeConfirmacion.Should().Be(fallarAntesDelPrimerCommit ? 2 : 1);
        }
        _publicaciones.Should().Equal(resultado.Valor);
        (await lectura.Documentos.AsNoTracking().SingleAsync()).Id.Should().Be(resultado.Valor);
        (await lectura.Visitas.AsNoTracking().SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().Be(horaDelAlta);

        _reloj.Avanzar();
        await using var posterior = Contexto();
        await Evaluador(posterior).EvaluarPorDocumentoAsync(resultado.Valor);
        (await posterior.Visitas.AsNoTracking().SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().Be(horaDelAlta);
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Trabajador)]
    [InlineData(AmbitoAplicacion.Empresa)]
    public async Task Cancelar_la_peticion_justo_tras_el_commit_no_impide_el_sello(AmbitoAplicacion ambito)
    {
        var orden = await PrepararVisitaAsync(ambito);
        using var peticion = new CancellationTokenSource();
        await using var escritura = Contexto(cancelacion: peticion);
        await using var lectura = Contexto();
        using var servicios = Suscriptores(escritura, lectura);
        var handler = CrearHandler(escritura, new Mediator(servicios));

        var resultado = await handler.Handle(orden, peticion.Token);

        peticion.IsCancellationRequested.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        _publicaciones.Should().Equal(resultado.Valor);
        (await lectura.Visitas.AsNoTracking().SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().Be(_reloj.GetUtcNow().UtcDateTime);
    }

    private async Task SembrarAdjuntoAsync()
    {
        await using (var siembra = Contexto())
        {
            var conversacion = new Conversacion("Documentación recibida");
            siembra.Conversaciones.Add(conversacion);
            await siembra.SaveChangesAsync();
            var mensaje = conversacion.AgregarMensaje(DireccionMensaje.Entrante, CanalConversacion.Correo,
                "prueba@example.org", "Adjunto el certificado");
            await siembra.SaveChangesAsync();
            siembra.AdjuntosMensaje.Add(new AdjuntoMensaje(mensaje.Id, "prueba.pdf", "application/pdf", 1024, "adjuntos/prueba.pdf"));
            await siembra.SaveChangesAsync();
        }
    }

    [Theory]
    [InlineData(AmbitoAplicacion.Empresa, true)]
    [InlineData(AmbitoAplicacion.Trabajador, true)]
    [InlineData(AmbitoAplicacion.Trabajador, false)]
    public async Task Un_fallo_transitorio_antes_de_guardar_no_repite_el_alta_sin_el_adjunto(
        AmbitoAplicacion ambito, bool alObtenerXid)
    {
        var orden = await PrepararVisitaAsync(ambito);
        await SembrarAdjuntoAsync();
        var fallo = new FalloAntesDeGuardar(alObtenerXid);
        await using var escritura = Contexto(fallo);
        await using var lectura = Contexto();
        using var servicios = Suscriptores(escritura, lectura);
        var handler = CrearHandler(escritura, new Mediator(servicios), fallo);
        var id = Guid.NewGuid();
        var adjunto = await escritura.AdjuntosMensaje.SingleAsync();
        adjunto.FijarDestino(orden.TrabajadorId, orden.EmpresaId, orden.TipoDocumentoId);
        adjunto.MarcarAsignado(id, null, DateTime.UtcNow);

        Func<Task> crear = () => handler.Handle(orden with { DocumentoIdReservado = id }, CancellationToken.None);
        await crear.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage(alObtenerXid ? "*descartados antes de invocarla*" : "*reservó el Documento*");
        fallo.Provocado.Should().BeTrue();
        _publicaciones.Should().BeEmpty();
        (await lectura.Documentos.AnyAsync()).Should().BeFalse();
        var original = await lectura.AdjuntosMensaje.SingleAsync();
        original.DocumentoId.Should().BeNull();
        original.DestinoTrabajadorId.Should().BeNull();
        original.DestinoEmpresaId.Should().BeNull();
        (await lectura.Visitas.SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().BeNull();
    }

    private sealed class FalloAntesDeGuardar(bool alObtenerXid) : DbCommandInterceptor, IInvalidadorAlcance
    {
        public bool Provocado { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (alObtenerXid && command.CommandText.Contains("pg_current_xact_id()", StringComparison.Ordinal))
                FallarUnaVez();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public void Invalidar()
        {
            if (!alObtenerXid) FallarUnaVez();
        }

        private void FallarUnaVez()
        {
            if (Provocado) return;
            Provocado = true;
            throw new TimeoutException("Fallo transitorio antes del guardado del Documento.");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_destino_del_adjunto_y_el_alta_se_confirman_o_se_deshacen_juntos(bool revertir)
    {
        var orden = await PrepararVisitaAsync(AmbitoAplicacion.Trabajador);
        await SembrarAdjuntoAsync();

        var corte = new PerdidaDeRespuestaDelCommit(fallarPrimerIntento: revertir);
        await using var escritura = Contexto(corte);
        await using var lectura = Contexto();
        using var servicios = Suscriptores(escritura, lectura);
        var handler = CrearHandler(escritura, new Mediator(servicios));
        var id = Guid.NewGuid();
        var reservada = orden with { DocumentoIdReservado = id };
        var adjunto = await escritura.AdjuntosMensaje.SingleAsync();
        adjunto.FijarDestino(orden.TrabajadorId, null, orden.TipoDocumentoId);
        adjunto.MarcarAsignado(id, null, DateTime.UtcNow);

        if (revertir)
        {
            Func<Task> crear = () => handler.Handle(reservada, CancellationToken.None);
            await crear.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reservó el Documento*");
            _publicaciones.Should().BeEmpty();
            (await lectura.Documentos.AnyAsync()).Should().BeFalse();
            (await lectura.AdjuntosMensaje.SingleAsync()).DestinoTrabajadorId.Should().BeNull();
            (await lectura.AdjuntosMensaje.SingleAsync()).DocumentoId.Should().BeNull();
            (await lectura.Visitas.SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().BeNull();
        }
        else
        {
            var resultado = await handler.Handle(reservada, CancellationToken.None);
            resultado.EsExitoso.Should().BeTrue();
            resultado.Valor.Should().Be(id);
            _publicaciones.Should().Equal(id);
            (await lectura.Documentos.SingleAsync()).Id.Should().Be(id);
            (await lectura.AdjuntosMensaje.SingleAsync()).DestinoTrabajadorId.Should().Be(orden.TrabajadorId);
            (await lectura.AdjuntosMensaje.SingleAsync()).DocumentoId.Should().Be(id);
            (await lectura.Visitas.AsNoTracking().SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().Be(_reloj.GetUtcNow().UtcDateTime);
        }

        corte.IntentosDeConfirmacion.Should().Be(1);
        corte.Provocada.Should().Be(!revertir);
    }

    [Fact]
    public async Task La_subida_con_transaccion_exterior_no_publica_ni_confirma_por_su_cuenta()
    {
        var orden = await PrepararVisitaAsync(AmbitoAplicacion.Trabajador);
        await using var escritura = Contexto();
        await using var lectura = Contexto();
        using var servicios = Suscriptores(escritura, lectura);
        var handler = CrearHandler(escritura, new Mediator(servicios));
        await using var exterior = await escritura.Database.BeginTransactionAsync();

        var resultado = await handler.Handle(orden with { DifierePublicacion = true }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        (await escritura.Documentos.AnyAsync(d => d.Id == resultado.Valor)).Should().BeTrue();
        (await lectura.Documentos.AnyAsync()).Should().BeFalse();
        await exterior.RollbackAsync();
        _publicaciones.Should().BeEmpty();
        (await lectura.Documentos.AnyAsync()).Should().BeFalse();
        (await lectura.Visitas.SingleAsync()).FechaHoraExpedienteCompletoUtc.Should().BeNull();
    }

    private async Task<CrearDocumentoCommand> PrepararVisitaAsync(AmbitoAplicacion ambito)
    {
        var hoy = DiaDeNegocio.Hoy(_reloj);
        var clienteEmpresarial = Empresa.CrearComoCliente("Destino S.L.", "B12345674", false, null, null);
        var empresa = new Empresa("Montajes S.L.", "B87654323");
        var centro = new Centro(clienteEmpresarial.Id, empresa.Id, "Planta");
        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "García", "77189989B");
        var tipo = new TipoDocumento("Certificado", 12, true, 1, ambito, RequisitoDocumental.Si);
        var visita = new Visita(centro.Id, hoy.AddDays(2), hoy.AddDays(3), null);
        visita.RegistrarOrigenSolicitud(Guid.NewGuid(), _reloj.GetUtcNow().UtcDateTime.AddHours(-1));
        await using var contexto = Contexto();
        contexto.AddRange(new ParametroSistema(30, 15), clienteEmpresarial, empresa, centro, trabajador, tipo,
            new TipoDocumentoCentro(tipo.Id, centro.Id, incluido: true, bloqueaAcceso: true),
            new Asignacion(trabajador.Id, centro.Id, hoy), visita, new VisitaTrabajador(visita.Id, trabajador.Id));
        await contexto.SaveChangesAsync();
        (await Evaluador(contexto).EvaluarAsync(visita.Id)).Should().BeFalse("falta el último Documento");
        return new CrearDocumentoCommand(ambito == AmbitoAplicacion.Trabajador ? trabajador.Id : null, null,
            ambito == AmbitoAplicacion.Empresa ? empresa.Id : null, null, null, tipo.Id, hoy, null, null, null);
    }

    private CrearDocumentoCommandHandler CrearHandler(CaeManagerDbContext contexto, IPublisher publisher,
        IInvalidadorAlcance? invalidador = null)
    {
        var transaccion = new TransaccionDeComando(contexto);
        return new CrearDocumentoCommandHandler(
            new DocumentoRepository(contexto), contexto, contexto, contexto, contexto, contexto, contexto,
            new TrabajoAnalisisDocumentoRepository(contexto), new CurrentUserServiceFalso(),
            AltaAcreditacionesDePrueba.Con(contexto), publisher, new AlcanceDatosServiceFalso(),
            new VerificadorArchivoAlmacenadoPermisivo(), new SerializacionAltasAcreditacionEmpresa(contexto, transaccion, _tenant),
            AltaAcreditacionesDePrueba.GestionAutomatica(contexto), new ActorAuditoriaFijoFalso(), transaccion, invalidador);
    }

    private ServiceProvider Suscriptores(CaeManagerDbContext escritura, CaeManagerDbContext lectura) =>
        new ServiceCollection()
            .AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(new Observador(escritura, lectura, _publicaciones))
            .AddSingleton<INotificationHandler<DocumentacionCambiadaEvent>>(
                new EvaluarExpedienteAlCambiarDocumentacionHandler(Evaluador(lectura),
                    NullLogger<EvaluarExpedienteAlCambiarDocumentacionHandler>.Instance))
            .BuildServiceProvider();

    private EvaluadorExpedienteVisitaService Evaluador(CaeManagerDbContext contexto) =>
        new(contexto, contexto, contexto, contexto,
            new EvaluacionDeAccesoPorCentroService(contexto, contexto, contexto, contexto, contexto, new AlcanceDatosServiceFalso()),
            contexto, new VisitaRepository(contexto), contexto, NullLogger<EvaluadorExpedienteVisitaService>.Instance, _reloj);

    private CaeManagerDbContext Contexto(IInterceptor? corte = null, CancellationTokenSource? cancelacion = null)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(_cadena, npgsql =>
        {
            npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
            if (corte is not null) npgsql.EnableRetryOnFailure();
        });
        opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(Guid.NewGuid()))),
            new TenantSelladoInterceptor(_tenant), new ConcurrenciaOptimistaInterceptor());
        if (corte is not null) opciones.AddInterceptors(corte);
        if (cancelacion is not null) opciones.AddInterceptors(new CancelacionTrasConfirmar(cancelacion));
        return new CaeManagerDbContext(opciones.Options, new EphemeralDataProtectionProvider(), _tenant);
    }

    private sealed class CancelacionTrasConfirmar(CancellationTokenSource peticion) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            peticion.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class Observador(CaeManagerDbContext escritura, CaeManagerDbContext lectura, List<Guid> publicaciones)
        : INotificationHandler<DocumentacionCambiadaEvent>
    {
        public async Task Handle(DocumentacionCambiadaEvent notification, CancellationToken cancellationToken)
        {
            escritura.Database.CurrentTransaction.Should().BeNull();
            (await lectura.Documentos.AnyAsync(d => d.Id == notification.DocumentoId, cancellationToken))
                .Should().BeTrue("otra conexión ya debe ver el alta");
            publicaciones.Add(notification.DocumentoId);
        }
    }

    private sealed class Reloj : TimeProvider
    {
        private DateTimeOffset _ahora = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public override DateTimeOffset GetUtcNow() => _ahora;
        public void Avanzar() => _ahora = _ahora.AddHours(1);
    }
}
