using System.Collections.Concurrent;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.InvitarAlAltaTec;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.CotejarCifEmpresaContratista;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerEstadoInvitacionAltaTec;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

public partial class ContratosAccesoBajoRuntimeTests
{
    private const string CorreoContacto = "contacto@example.test";

    [Fact]
    public async Task La_invitacion_rechaza_transacciones_exteriores_y_cambios_pendientes_del_circuito()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var invitaciones = new InvitacionAltaTecRepository(contexto);
        invitaciones.PuedeIniciar.Should().BeTrue();
        await using (var exterior = await contexto.Database.BeginTransactionAsync())
            invitaciones.PuedeIniciar.Should().BeFalse();
        using (var ambiental = new System.Transactions.TransactionScope())
            invitaciones.PuedeIniciar.Should().BeFalse();
        invitaciones.PuedeIniciar.Should().BeTrue();

        var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.EstablecerContacto("Contacto pendiente", CorreoContacto);
        invitaciones.PuedeIniciar.Should().BeFalse();
        contexto.ChangeTracker.HasChanges().Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dos_peticiones_que_ya_cotejaron_solo_llaman_una_vez_al_transporte_y_con_reserva_confirmada(bool reintento)
    {
        var reloj = new RelojInvitacion(DateTimeOffset.FromUnixTimeSeconds(TimeProvider.System.GetUtcNow().ToUnixTimeSeconds()));
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var comando = await PrepararInvitacionAsync(ahora, reintento);
        var transporte = new TransporteInvitacion(this);
        await using var proveedor = AplicacionInvitaciones(reloj, transporte, sincronizarCotejos: true);
        await using var primero = proveedor.CreateAsyncScope();
        await using var segundo = proveedor.CreateAsyncScope();
        var db = primero.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        db.Should().NotBeSameAs(segundo.ServiceProvider.GetRequiredService<CaeManagerDbContext>());
        (await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        // La conexión de control ve todos los Tenants, incluido el Tenant de plataforma.
        await using var control = Contexto(_propietario.Id);
        var idsTenants = control.Tenants.IgnoreQueryFilters().Select(t => t.Id);
        var idsAntes = await idsTenants.ToListAsync();

        // Antes de enviar se ofrece: la consulta lee las Participaciones y sin ellas nadie podría invitar.
        (await primero.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerEstadoInvitacionAltaTecQuery(_contratoVigente)))!
            .PuedeEnviar.Should().BeTrue();

        var resultados = await Task.WhenAll(
            primero.ServiceProvider.GetRequiredService<ISender>().Send(comando),
            segundo.ServiceProvider.GetRequiredService<ISender>().Send(comando));

        resultados.Should().Contain(r => r.EsExitoso);
        transporte.Destinatarios.Should().ContainSingle().Which.Should().Be(CorreoContacto);
        transporte.Reservas.Should().ContainSingle().Which.Should().Be(EstadoInvitacionAltaTecInbound.ResultadoIncierto);
        await using var lectura = proveedor.CreateAsyncScope();
        var mediador = lectura.ServiceProvider.GetRequiredService<ISender>();
        var consulta = new ObtenerEstadoInvitacionAltaTecQuery(_contratoVigente);
        var estado = await mediador.Send(consulta);
        estado.Should().NotBeNull();
        estado!.Estado.Should().Be(EstadoInvitacionAltaTecInbound.Enviada);
        estado.PuedeEnviar.Should().BeFalse();
        (await mediador.Send(new ObtenerEstadoInvitacionAltaTecQuery(_contratoAjeno))).Should().BeNull();
        await mediador.Send(comando);
        transporte.Destinatarios.Should().HaveCount(1);

        var fila = await control.InvitacionesAltaTecInbound.IgnoreQueryFilters().SingleAsync();
        fila.ContratoAccesoId.Should().Be(_contratoVigente);
        estado.Version.Should().Be(fila.Version);
        fila.Intentos.Should().Be(reintento ? 2 : 1);
        fila.UltimoIntentoEnUtc.Should().Be(ahora);
        fila.EnviadaEnUtc.Should().Be(ahora);
        var trazas = await control.ConsultasCifInbound.IgnoreQueryFilters().ToListAsync();
        trazas.Should().HaveCount(2).And.OnlyContain(t => t.UsuarioConsultanteId == _administrador && !t.Encontrado);
        var auditoria = await control.RegistrosAuditoria.IgnoreQueryFilters().Where(r => r.EntidadId == fila.Id).ToListAsync();
        auditoria.Should().HaveCount(reintento ? 2 : 3).And.OnlyContain(r => r.UsuarioId == _administrador);
        auditoria.Count(r => r.Accion == "Creado").Should().Be(reintento ? 0 : 1);
        auditoria.Count(r => r.Accion == "Modificado").Should().Be(2);
        foreach (var registro in auditoria)
            (registro.DatosAntes + registro.DatosDespues).Should().NotContain(CorreoContacto);
        (await control.SolicitudesAlta.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await control.CifsPropietarioTenant.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await idsTenants.ToListAsync()).Should().BeEquivalentTo(idsAntes);
        (await control.ContratosAcceso.IgnoreQueryFilters().AnyAsync(c => c.TenantContratistaId != null)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Con_cualquiera_de_las_dos_opciones_apagada_no_hay_cotejo_solicitud_ni_correo(bool invitacion, bool alta)
    {
        var reloj = TimeProvider.System;
        var comando = await PrepararInvitacionAsync(reloj.GetUtcNow().UtcDateTime, reintento: false);
        var transporte = new TransporteInvitacion(this);
        await using var proveedor = AplicacionInvitaciones(reloj, transporte, invitacion, alta);
        await using var ambito = proveedor.CreateAsyncScope();
        var mediador = ambito.ServiceProvider.GetRequiredService<ISender>();

        var estado = await mediador.Send(new ObtenerEstadoInvitacionAltaTecQuery(_contratoVigente));
        estado!.SinContacto.Should().BeFalse();
        estado.PuedeEnviar.Should().BeFalse();
        (await mediador.Send(comando)).Error.Codigo.Should().Be("InvitacionAltaTec.NoDisponible");
        transporte.Destinatarios.Should().BeEmpty();
        await using var control = Contexto(_propietario.Id);
        (await control.ConsultasCifInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await control.InvitacionesAltaTecInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    private static ProductoContratado ProductoInbound(DateTime ahora) =>
        ProductoContratado.Contratar(
            LineaProductoContratado.Inbound,
            "cus_PagadorInvitaciones",
            TramoTrabajadoresActivos.De1A10,
            ModalidadSuscripcionAlta.Anual,
            ahora.AddDays(-1),
            ahora);

    private async Task<InvitarAlAltaTecCommand> PrepararInvitacionAsync(DateTime ahora, bool reintento)
    {
        await using var siembra = Contexto(_propietario.Id);
        siembra.ProductosContratados.Add(ProductoInbound(ahora));
        var contrato = await siembra.ContratosAcceso.SingleAsync(c => c.Id == _contratoVigente);
        contrato.EstablecerContacto("Persona de contacto", CorreoContacto);
        InvitacionAltaTecInbound? fallida = null;
        if (reintento)
        {
            fallida = InvitacionAltaTecInbound.Solicitar(_contratoVigente, ahora.AddDays(-1));
            fallida.ReservarEnvio(ahora.AddDays(-1));
            fallida.ConfirmarFalloSinEnvio();
            siembra.InvitacionesAltaTecInbound.Add(fallida);
        }
        await siembra.SaveChangesAsync();
        return new(_contratoVigente, contrato.Version, fallida?.Version);
    }

    private ServiceProvider AplicacionInvitaciones(
        TimeProvider reloj, IEmailService transporte, bool invitacion = true, bool alta = true, bool sincronizarCotejos = false,
        IInterceptor? interceptorDeGuardado = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"invitacion-inbound-{Guid.NewGuid():N}"),
            ["Inbound:InvitacionAltaTec:Habilitada"] = invitacion.ToString(),
            ["AltaAutonoma:Habilitada"] = alta.ToString(),
            ["Smtp:UrlBasePublica"] = "https://ejemplo.test",
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        if (interceptorDeGuardado is not null)
            builder.Services.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(interceptorDeGuardado));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(BaseDatosPostgresDePruebas.FirmanteContextoRls);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(
            _administrador,
            Roles.Administrador,
            _propietario.Id,
            papel: PapelActivo.TenantDeOrigen));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _propietario.Id });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_administrador)));
        builder.Services.AddSingleton(reloj);
        builder.Services.AddSingleton(transporte);
        if (sincronizarCotejos)
            builder.Services.AddSingleton<IPipelineBehavior<CotejarCifEmpresaContratistaQuery, Result<CotejoCifEmpresaContratistaDto>>, EsperarAmbosCotejos>();
        return builder.Services.BuildServiceProvider();
    }

    private sealed class RelojInvitacion(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    // Los dos cotejos ya han consumido cuota y liberado sus bloqueos antes de que cualquiera pueda reservar.
    private sealed class EsperarAmbosCotejos : IPipelineBehavior<CotejarCifEmpresaContratistaQuery, Result<CotejoCifEmpresaContratistaDto>>
    {
        private readonly TaskCompletionSource _ambos = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cotejos;

        public async Task<Result<CotejoCifEmpresaContratistaDto>> Handle(
            CotejarCifEmpresaContratistaQuery request,
            RequestHandlerDelegate<Result<CotejoCifEmpresaContratistaDto>> next,
            CancellationToken cancellationToken)
        {
            var resultado = await next(cancellationToken);
            if (Interlocked.Increment(ref _cotejos) == 2)
                _ambos.SetResult();
            await _ambos.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return resultado;
        }
    }

    private sealed class TransporteInvitacion(ContratosAccesoBajoRuntimeTests prueba) : IEmailService
    {
        public ConcurrentQueue<string> Destinatarios { get; } = new();
        public ConcurrentQueue<EstadoInvitacionAltaTecInbound?> Reservas { get; } = new();

        public async Task<Result> EnviarAsync(
            string destinatarioEmail,
            string asunto,
            string cuerpoHtml,
            TipoAvisoCorreo tipo,
            string? responderA = null,
            CancellationToken cancellationToken = default)
        {
            Destinatarios.Enqueue(destinatarioEmail);
            await using var lectura = prueba.Contexto(prueba._propietario.Id, prueba._administrador);
            var fila = await lectura.InvitacionesAltaTecInbound.SingleOrDefaultAsync(cancellationToken);
            Reservas.Enqueue(fila?.Estado);
            return Result.Exito();
        }
    }
}
