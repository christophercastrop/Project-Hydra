using CaeManager.Application.Comercial.Common;
using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Comercial;

/// <summary>
/// El webhook de Stripe con el guardado de producción: identidad de tráfico, RLS, interceptores de auditoría y de
/// sellado de Tenant, y sin sesión ni Tenant actual, como llega la petición.
/// </summary>
public class WebhookSuscripcionPorTenantBeneficiarioTests : IAsyncLifetime
{
    private readonly Tenant _a = new("Tenant beneficiario A");
    private readonly Tenant _b = new("Tenant beneficiario B");
    private ArnesDeArranqueRuntime _arnes = null!;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);
        _a.VincularSuscripcionStripe("cus_a", "sub_a", EstadoComercialTenant.Activa);
        _b.VincularSuscripcionStripe("cus_b", "sub_b", EstadoComercialTenant.Activa);
        foreach (var tenant in new[] { _a, _b })
        {
            using var ambito = AmbitoTenantExplicito.Establecer(tenant.Id);
            await using var alta = _arnes.Servicios.CreateAsyncScope();
            var db = alta.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            db.Tenants.Add(tenant);
            await db.SaveChangesAsync();
        }
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    /// <summary>El evento dice «activa» y Stripe reporta «cancelada»: es también el caso de un evento atrasado.</summary>
    [Fact]
    public async Task El_webhook_actualiza_y_audita_solo_el_Tenant_beneficiario_de_la_suscripcion_notificada()
    {
        var antes = await LeerAsync(_a.Id);
        var stripe = new StripeDePrueba();

        (await ProcesarAsync("sub_b", stripe)).Should().Be(ResultadoWebhookSuscripcion.Aplicado);

        stripe.Consultadas.Should().Equal("sub_b");
        var b = await LeerAsync(_b.Id);
        b.EstadoComercial.Should().Be(EstadoComercialTenant.Suspendida);
        b.StripeSubscriptionId.Should().Be("sub_b");
        b.StripeCustomerId.Should().Be("cus_b");
        var a = await LeerAsync(_a.Id);
        a.EstadoComercial.Should().Be(EstadoComercialTenant.Activa);
        a.EstadoComercialActualizadoEnUtc.Should().Be(antes.EstadoComercialActualizadoEnUtc);
        (await CambiosAuditadosAsync(_b.Id)).Should().Equal(_b.Id);
        (await CambiosAuditadosAsync(_a.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task Un_evento_repetido_no_vuelve_a_escribir_ni_a_auditar()
    {
        var stripe = new StripeDePrueba();
        (await ProcesarAsync("sub_b", stripe)).Should().Be(ResultadoWebhookSuscripcion.Aplicado);
        var tras = await LeerAsync(_b.Id);

        (await ProcesarAsync("sub_b", stripe)).Should().Be(ResultadoWebhookSuscripcion.SinCambios);

        (await LeerAsync(_b.Id)).EstadoComercialActualizadoEnUtc.Should().Be(tras.EstadoComercialActualizadoEnUtc);
        (await CambiosAuditadosAsync(_b.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task Una_suscripcion_desconocida_no_consulta_ni_escribe_en_ningun_Tenant()
    {
        var stripe = new StripeDePrueba();

        (await ProcesarAsync("sub_otra", stripe)).Should().Be(ResultadoWebhookSuscripcion.SinTenantVinculado);

        stripe.Consultadas.Should().BeEmpty();
        foreach (var tenant in new[] { _a, _b })
        {
            (await LeerAsync(tenant.Id)).EstadoComercial.Should().Be(EstadoComercialTenant.Activa);
            (await CambiosAuditadosAsync(tenant.Id)).Should().BeEmpty();
        }
    }

    /// <summary>
    /// Dos entregas de la misma Subscription a la vez: la segunda pide reintento mientras la primera consulta a Stripe,
    /// y el reintento no encuentra nada que cambiar. Un solo cambio y una sola fila de auditoría.
    /// </summary>
    [Fact]
    public async Task Dos_eventos_a_la_vez_dejan_un_solo_cambio_y_una_sola_fila_de_auditoria()
    {
        var retenida = new StripeDePrueba { Esperar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var primera = ProcesarAsync("sub_b", retenida);
        await retenida.Consultando.Task.WaitAsync(TimeSpan.FromMinutes(1));

        try
        {
            (await ProcesarAsync("sub_b", new StripeDePrueba())).Should().Be(ResultadoWebhookSuscripcion.SuscripcionOcupada);
        }
        finally
        {
            retenida.Esperar.SetResult();
        }

        (await primera).Should().Be(ResultadoWebhookSuscripcion.Aplicado);
        (await ProcesarAsync("sub_b", new StripeDePrueba())).Should().Be(ResultadoWebhookSuscripcion.SinCambios);
        (await CambiosAuditadosAsync(_b.Id)).Should().ContainSingle();
    }

    /// <summary>Una petición: su propio contexto, el actor que declara el filtro del endpoint y ningún Tenant.</summary>
    private async Task<ResultadoWebhookSuscripcion> ProcesarAsync(string idSuscripcion, IPaymentProvider stripe)
    {
        await using var peticion = _arnes.Servicios.CreateAsyncScope();
        using var actor = AmbitoActorAuditoria.EstablecerIntegracionExterna();
        var db = peticion.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var procesador = new ProcesadorWebhookSuscripcion(
            db, stripe, new TransaccionDeComando(db), new BloqueoSuscripcionStripe(db), db, db)
        {
            // Una prueba retiene la consulta a propósito: el plazo real no debe cortarla en un equipo saturado.
            LimiteConsulta = TimeSpan.FromMinutes(1),
        };
        var evento = new EventoWebhookProveedorDto("customer.subscription.updated",
            new SuscripcionProveedorDto(idSuscripcion, "cus_b", EstadoSuscripcionProveedor.Activa));
        return (await procesador.ProcesarAsync(evento, CancellationToken.None)).Resultado;
    }

    private async Task<Tenant> LeerAsync(Guid tenantId)
    {
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().Tenants.AsNoTracking()
            .SingleAsync(t => t.Id == tenantId);
    }

    /// <summary>Los Tenants cuyo cambio figura en la auditoría que ve <paramref name="tenantId"/>.</summary>
    private async Task<List<Guid>> CambiosAuditadosAsync(Guid tenantId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(tenantId);
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>().RegistrosAuditoria.AsNoTracking()
            .Where(r => r.EntidadTipo == nameof(Tenant) && r.Accion == "Modificado")
            .Select(r => r.EntidadId).ToListAsync();
    }

    private sealed class StripeDePrueba : IPaymentProvider
    {
        public string Codigo => "prueba";
        public List<string> Consultadas { get; } = [];
        public TaskCompletionSource Consultando { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Esperar { get; init; }

        public Result<EventoWebhookProveedorDto> VerificarYLeerWebhook(string payloadJson, string? firma) =>
            throw new NotSupportedException();

        public async Task<Result<SuscripcionProveedorDto>> ObtenerSuscripcionAsync(
            string idSuscripcion, CancellationToken cancellationToken = default)
        {
            Consultadas.Add(idSuscripcion);
            Consultando.TrySetResult();
            if (Esperar is not null)
                await Esperar.Task.WaitAsync(cancellationToken);
            return Result.Exito(new SuscripcionProveedorDto(idSuscripcion, "cus_b", EstadoSuscripcionProveedor.Cancelada));
        }
    }
}
