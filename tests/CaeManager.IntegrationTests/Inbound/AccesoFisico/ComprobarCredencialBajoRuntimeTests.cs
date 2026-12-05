using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// La comprobación de una credencial en portería (<see cref="ComprobarCredencialQueryHandler"/>) bajo <c>cae_app_runtime</c> con
/// contexto firmado y el handler resuelto del contenedor de producción (AddApplication + AddInfrastructure). Lo que se prueba
/// aquí, y no en Application: que el <see cref="ILectorUltimoRegistroAcceso"/> registrado lee la bitácora bajo RLS en el mismo
/// <see cref="CaeManagerDbContext"/> con ámbito en el que el repositorio de las lecturas auditadas guarda la traza de O0-1, y que
/// esa lectura no deja cambios pendientes: si los dejara, el repositorio fallaría cerrado y la comprobación no llegaría a la
/// portería. Del contenedor solo se sustituyen la persona de la sesión, el Tenant actual, el actor de auditoría, el alcance de
/// datos y el firmante (la firma se prueba en AF-05a).
/// </summary>
public class ComprobarCredencialBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tecT = new("Tenant TEC T");
    private readonly Guid _gestor = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private RegistroAcceso.LugarRegistroAcceso _asignado = null!;
    private CredencialAcceso _credencial = null!;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tecT);
            await contexto.SaveChangesAsync();
        }

        _asignado = await SembrarCentroAsync("Nave logística norte");

        await using (var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
        {
            _credencial = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, _trabajador, "Ana Pérez", "12345678Z"), _gestor, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(_credencial);
            contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, _asignado.CentroId));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    // Decisión del 2026-11-25 (O0-3b): con la credencial revocada y una entrada abierta suya en el Centro, la portería solo ve
    // la salida. La entrada abierta solo la encuentra la lectura de la bitácora; sin ella, «credencial no válida» sin nombre.
    [Fact]
    public async Task Con_la_credencial_revocada_y_una_entrada_abierta_la_porteria_solo_ve_la_salida_y_la_traza_lleva_la_marca()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            var credencial = await contexto.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
            credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestor, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        await using var servicios = ComponerAplicacion();
        await using var ambito = servicios.CreateAsyncScope();
        var proveedor = ambito.ServiceProvider;
        var contextoDelAmbito = proveedor.GetRequiredService<CaeManagerDbContext>();
        proveedor.GetRequiredService<ILectorUltimoRegistroAcceso>().Should().BeSameAs(
            proveedor.GetRequiredService<IRegistroAccesoRepository>(),
            "la lectura de la comprobación es el repositorio de la bitácora del ámbito, con su mismo contexto");
        var handler = proveedor.GetRequiredService<IRequestHandler<ComprobarCredencialQuery, Result<ComprobacionCredencialDto>>>();
        handler.Should().BeOfType<ComprobarCredencialQueryHandler>();

        var resultado = await handler.Handle(new ComprobarCredencialQuery("token", _asignado.CentroId), CancellationToken.None);

        // 1. Solo la salida: el nombre y el DNI parcial (decisión del 2026-12-05), y ningún otro dato.
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        var dto = resultado.Valor;
        (dto.Resultado, dto.SoloSalida, dto.Nombre, dto.DocumentoIdentidad).Should().Be(
            (ResultadoComprobacionCredencial.CredencialNoValida, true, "Ana Pérez", "****678Z"),
            "la lectura bajo RLS encuentra la entrada abierta de esa credencial en el Centro asignado");
        (dto.EmpresaContratistaId, dto.FechaMaxima, dto.TrabajadorId).Should().Be(
            ((Guid?)null, (DateOnly?)null, (Guid?)null));

        // 3. La lectura no dejó nada pendiente en el contexto del ámbito (si no, GuardarAsync habría fallado cerrado).
        contextoDelAmbito.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Should().BeEmpty("la traza se guardó y nada ajeno queda para el próximo guardado del circuito");

        // 2. La traza de O0-1, guardada bajo el runtime, con la marca de solo salida y nada del Trabajador.
        await using var control = Contexto(_tceX.Id);
        var traza = await control.RegistrosAuditoria.AsNoTracking().SingleAsync(r =>
            r.EntidadTipo == RegistroAuditoria.EntidadTipoComprobacionCredencial && r.EntidadId == _asignado.CentroId);
        (traza.Accion, traza.UsuarioId).Should().Be((RegistroAuditoria.AccionCredencialComprobada, (Guid?)_portero));
        traza.DatosDespues.Should().Be("{\"Resultado\":\"CredencialNoValida\",\"SoloSalida\":true}");
        traza.DatosDespues.Should().NotContain("Ana").And.NotContain("12345678").And.NotContain("678Z")
            .And.NotContain(_trabajador.ToString());

        // Comprobar no escribe en la bitácora: sigue la entrada sola.
        (await control.RegistrosAcceso.CountAsync()).Should().Be(1);
    }

    /// <summary>
    /// La composición real de la aplicación, como <c>CobrosLiquidacionOperadorCaeRlsTests</c>: el handler, sus repositorios y el
    /// <see cref="CaeManagerDbContext"/> con ámbito salen del contenedor de producción, y el tráfico va como cae_app_runtime.
    /// </summary>
    private ServiceProvider ComponerAplicacion()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), "comprobar-credencial-" + Guid.NewGuid().ToString("N")),
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(
            _portero, Roles.ControlAcceso, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen));
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _tceX.Id });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorFijo(ActorAuditoria.Normal(_portero)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        builder.Services.AddSingleton<IFirmanteCredencialAcceso>(new FirmanteQueAcepta(_credencial, _asignado.CentroId));
        builder.Services.TryAddSingleton(TimeProvider.System);
        // Nada de este test envía correo; si algo lo intentara, no sale.
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        return builder.Services.BuildServiceProvider();
    }

    private RegistroAcceso Entrada(RegistroAcceso.LugarRegistroAcceso lugar, Guid clave)
    {
        var ahora = DateTime.UtcNow.AddMinutes(-30);
        return RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, clave);
    }

    private async Task<RegistroAcceso.LugarRegistroAcceso> SembrarCentroAsync(string nombre)
    {
        await using var contexto = Contexto(_tceX.Id);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial de X", "B10380186", false, null, null);
        var contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, nombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contratista.Id);
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, string rol = Roles.GestorCae)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, rol, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Cualquier token es la credencial sembrada en el Centro pedido, con la fecha máxima a 30 días.</summary>
    private sealed class FirmanteQueAcepta(CredencialAcceso credencial, Guid centroId) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencialParaFirmar) => throw new NotSupportedException();

        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(30))]);

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }

    /// <summary>La portería, sin Sesión Privilegiada ni Operación delegada.</summary>
    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
