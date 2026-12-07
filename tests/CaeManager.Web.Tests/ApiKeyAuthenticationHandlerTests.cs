using CaeManager.Application.Common;
using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Web.Tests.Email;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;

namespace CaeManager.Web.Tests;

public class ApiKeyAuthenticationHandlerTests
{
    // Autenticar exige que siga abierta la ventana de Soporte en que se emitió la clave
    // (CriterioSoporteClaveApi.PuedeAutenticar): con la ventana cerrada, retirada, vencida o
    // reabierta, la clave ya no vale. El Tenant propietario se comprueba en ClaveApiRepository.
    [Theory]
    [InlineData("legitima", true)]
    [InlineData("legitima con fallo de registro", true)]
    [InlineData("soporte hacia otro Tenant con fallo de registro", false)]
    [InlineData("caducada", false)]
    [InlineData("revocada", false)]
    [InlineData("soporte con ventana cerrada", false)]
    [InlineData("soporte retirado", false)]
    [InlineData("soporte vencido", false)]
    [InlineData("soporte reabierto tras emitir", false)]
    [InlineData("otra ventana abierta", false)]
    [InlineData("delegacion comercial del mismo origen", false)]
    [InlineData("soporte hacia otro Tenant", false)]
    [InlineData("sin delegacion", false)]
    [InlineData("cuenta emisora eliminada", false)]
    [InlineData("cuenta emisora desactivada", false)]
    public async Task Autentica_una_clave_vigente_si_sigue_abierta_la_ventana_de_soporte_en_que_se_emitio(string caso, bool acepta)
    {
        var falloDeRegistro = caso.EndsWith(" con fallo de registro", StringComparison.Ordinal);
        caso = caso.Replace(" con fallo de registro", "", StringComparison.Ordinal);
        const string secreto = "hydra_clave-ficticia-de-prueba";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secreto))).ToLowerInvariant();
        var tenant = Guid.NewGuid();
        var origen = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        var delegaciones = Delegaciones(caso, origen, tenant, ahora);
        var ventana = delegaciones.FirstOrDefault();
        var clave = new ClaveApi("ERP Alfa", "hydra_prueba", hash, Guid.NewGuid(), ahora.AddDays(30), "Prueba",
            caso == "otra ventana abierta" ? Guid.NewGuid() : ventana?.Id,
            caso == "soporte reabierto tras emitir" ? ahora.AddMinutes(-1) : ventana?.ActivadaEnUtc);
        Asignar(clave, nameof(ClaveApi.TenantId), tenant);
        if (caso == "caducada")
            Asignar(clave, nameof(ClaveApi.CaducaEnUtc), ahora.AddDays(-1));
        if (caso == "revocada") clave.Revocar();
        var repositorio = new Repositorio(clave, tenant, delegaciones,
            cuentaRespalda: caso is not ("cuenta emisora desactivada" or "cuenta emisora eliminada"));
        var guardado = new Guardado(falloDeRegistro ? new InvalidOperationException("persona@ejemplo.test") : null);
        var registro = new RegistroQueCapturaTodo<ApiKeyAuthenticationHandler>();
        using var servicios = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var logger = new FabricaDeRegistro(registro);
        var contexto = new DefaultHttpContext { RequestServices = servicios };
        contexto.Request.Headers.Authorization = $"ApiKey {secreto}";
        var handler = new ApiKeyAuthenticationHandler(new Opciones(), logger, UrlEncoder.Default, repositorio, guardado);
        await handler.InitializeAsync(new AuthenticationScheme("ApiKey", null, typeof(ApiKeyAuthenticationHandler)), contexto);

        var resultado = await handler.AuthenticateAsync();

        resultado.Succeeded.Should().Be(acepta);
        guardado.Veces.Should().Be(acepta ? 1 : 0);
        clave.UltimoUsoUtc.HasValue.Should().Be(acepta);
        if (acepta)
        {
            resultado.Principal!.FindFirstValue("tenant_id").Should().Be(tenant.ToString());
            resultado.Principal!.FindFirstValue(ClaimTypes.Role).Should().Be("Consulta");
            repositorio.RespaldoComprobado.Should().Be((tenant, clave.CreadaPorUsuarioId, clave.CreadoEnUtc),
                "el respaldo se mira en el Tenant propietario, en la cuenta emisora y contra la fecha de emisión");
        }
        AmbitoTenantExplicito.TenantIdActual.Should().BeNull();
        if (falloDeRegistro && acepta)
            registro.DebeRegistrarDiagnostico("No se pudo registrar el último uso de la clave",
                nameof(InvalidOperationException), $"ClaveApiId={clave.Id}");
        else
            registro.Entradas.Should().NotContain(e => e.Contenido.Contains("ClaveApiId=", StringComparison.Ordinal));
    }

    private static List<DelegacionTenant> Delegaciones(string caso, Guid origen, Guid tenant, DateTime ahora)
    {
        switch (caso)
        {
            case "sin delegacion":
                return [];
            case "delegacion comercial del mismo origen":
                return [new DelegacionTenant(origen, tenant)];
            case "soporte hacia otro Tenant":
                return [Abierta(DelegacionTenant.ParaSoporte(origen, Guid.NewGuid()), ahora)];
            case "soporte con ventana cerrada":
                return [DelegacionTenant.ParaSoporte(origen, tenant)];
            case "soporte retirado":
                var retirada = Abierta(DelegacionTenant.ParaSoporte(origen, tenant), ahora);
                retirada.Desactivar();
                return [retirada];
            case "soporte reabierto tras emitir":
                var reabierta = DelegacionTenant.ParaSoporte(origen, tenant);
                reabierta.ActivarParaSoporte("Prueba", ahora.AddHours(1), ahora.AddMinutes(1));
                return [reabierta];
            case "soporte vencido":
                var vencida = DelegacionTenant.ParaSoporte(origen, tenant);
                vencida.ActivarParaSoporte("Prueba", ahora.AddMinutes(-1), ahora.AddHours(-2));
                vencida.EstaVigente(ahora).Should().BeFalse();
                return [vencida];
            default:
                return [Abierta(DelegacionTenant.ParaSoporte(origen, tenant), ahora)];
        }
    }

    private static DelegacionTenant Abierta(DelegacionTenant delegacion, DateTime ahora)
    {
        delegacion.ActivarParaSoporte("Prueba", ahora.AddHours(1), ahora.AddMinutes(-1));
        return delegacion;
    }

    // El setter privado de una propiedad heredada solo se ve desde el tipo que la declara.
    private static void Asignar(ClaveApi clave, string propiedad, object valor)
    {
        var declarada = typeof(ClaveApi).GetProperty(propiedad)!.DeclaringType!.GetProperty(propiedad)!;
        declarada.SetValue(clave, valor);
    }

    private sealed class Opciones : IOptionsMonitor<ApiKeyAuthenticationSchemeOptions>
    {
        public ApiKeyAuthenticationSchemeOptions CurrentValue { get; } = new();
        public ApiKeyAuthenticationSchemeOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<ApiKeyAuthenticationSchemeOptions, string?> listener) => null;
    }

    private sealed class Guardado(Exception? fallo) : IUnitOfWork
    {
        public int Veces { get; private set; }

        public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            Veces++;
            return fallo is null ? Task.FromResult(1) : Task.FromException<int>(fallo);
        }
    }

    private sealed class FabricaDeRegistro(ILogger registro) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => registro;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    // Doble del repositorio que aplica el mismo criterio que ClaveApiRepository sobre una lista en
    // memoria: las delegaciones del caso, y si la cuenta emisora respalda la clave.
    private sealed class Repositorio(ClaveApi clave, Guid tenant, List<DelegacionTenant> delegaciones, bool cuentaRespalda) : IClaveApiRepository
    {
        public (Guid Tenant, Guid Cuenta, DateTime EmitidaEnUtc)? RespaldoComprobado { get; private set; }
        public Task<Guid?> ObtenerTenantPorHashAsync(string hashClave, CancellationToken cancellationToken = default)
        {
            AmbitoTenantExplicito.TenantIdActual.Should().BeNull();
            return Task.FromResult<Guid?>(hashClave == clave.HashClave ? tenant : null);
        }
        public Task<ClaveApi?> ObtenerPorHashAsync(string hashClave, CancellationToken cancellationToken = default)
        {
            AmbitoTenantExplicito.TenantIdActual.Should().Be(tenant);
            return Task.FromResult<ClaveApi?>(hashClave == clave.HashClave ? clave : null);
        }
        public Task<bool> ClaveSigueRespaldadaAsync(Guid tenantPropietarioId, Guid creadaPorUsuarioId, DateTime emitidaEnUtc, Guid? ventanaSoporteId, DateTime? ventanaSoporteAbiertaEnUtc, CancellationToken cancellationToken = default)
        {
            AmbitoTenantExplicito.TenantIdActual.Should().Be(tenant);
            RespaldoComprobado = (tenantPropietarioId, creadaPorUsuarioId, emitidaEnUtc);
            return Task.FromResult(cuentaRespalda && creadaPorUsuarioId == clave.CreadaPorUsuarioId
                && ventanaSoporteId is { } ventana && ventanaSoporteAbiertaEnUtc is { } abierta
                && delegaciones.AsQueryable().Any(CriterioSoporteClaveApi.PuedeAutenticar(ventana, abierta, tenantPropietarioId, DateTime.UtcNow)));
        }
        public Task<ClaveApi?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Agregar(ClaveApi clave) => throw new NotSupportedException();
    }
}
