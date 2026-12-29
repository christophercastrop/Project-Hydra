using CaeManager.Application.Common;
using CaeManager.Application.Configuracion.Commands.ActualizarSeguridadAcceso;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autenticacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Autenticacion;

/// <summary>
/// La generación de la política de la extensión (#2294, decisión del 2026-11-16) bajo la identidad de producción,
/// <c>cae_app_runtime</c>, con los interceptores y la RLS reales. El lector de producción lee la generación del Tenant
/// propietario que se le pasa y la de otro Tenant queda fuera de su alcance; acortar el plazo la sube en la base, en una
/// sola sentencia que no pierde subidas concurrentes; y guardar una copia rastreada anterior a una subida no la baja.
/// </summary>
public class GeneracionPoliticaExtensionBajoRolRuntimeTests : IAsyncLifetime
{
    private ArnesDeArranqueRuntime _arnes = null!;
    private Guid _tenantA;
    private Guid _tenantB;
    private Guid _sinAjustes;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var tenantActual = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_arnes.CadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);

        var a = new Tenant("Tenant A");
        var b = new Tenant("Tenant B");
        var c = new Tenant("Tenant sin fila de ajustes");
        propietario.Tenants.AddRange(a, b, c);
        await propietario.SaveChangesAsync();
        (_tenantA, _tenantB, _sinAjustes) = (a.Id, b.Id, c.Id);

        foreach (var tenant in new[] { _tenantA, _tenantB })
        {
            using var _ = AmbitoTenantExplicito.Establecer(tenant);
            var parametros = new ParametroSistema(30, 15);
            parametros.ActualizarSeguridadAcceso(20, exigeSegundoFactorTodosLosPerfiles: false);
            propietario.ParametrosSistema.Add(parametros);
            await propietario.SaveChangesAsync();
        }

        // El Tenant B parte de otra generación, para que leer la suya no se confunda con leer la del Tenant A.
        await propietario.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "ParametrosSistema" SET "GeneracionPoliticaExtension" = 7 WHERE "TenantId" = {_tenantB}""");
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    [Fact]
    public async Task El_lector_de_produccion_lee_como_runtime_la_politica_del_Tenant_propietario()
    {
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(0, 20));
        (await LeerAsync(_tenantB)).Should().Be(new PoliticaExtensionVigente(7, 20),
            "cada Tenant propietario lee su propia fila, no la primera visible");
        (await LeerAsync(_sinAjustes)).Should().BeNull("sin fila visible no hay generación que valga: fallo cerrado");
    }

    /// <summary>
    /// Una fila guardada con un máximo anterior se lee con el máximo vigente, sin reescribirla. Guardar después un plazo
    /// admitido compara con lo guardado y sube la generación.
    /// </summary>
    [Fact]
    public async Task Un_plazo_guardado_por_encima_del_maximo_se_lee_como_el_maximo()
    {
        using (var ambito = _arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            (await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().ParametrosSistema
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.MinutosInactividadSesion, 480))).Should().Be(1);

        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(0, 30));

        // El cambio del segundo factor conserva incluso el plazo antiguo sin normalizar.
        (await GuardarAsync(_tenantA, new(null, new(false, true)))).EsExitoso.Should().BeTrue();
        using (var ambito = _arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            var fila = await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().ParametrosSistema.SingleAsync();
            fila.MinutosInactividadSesion.Should().Be(480);
            fila.GeneracionPoliticaExtension.Should().Be(0);
            fila.ExigeSegundoFactorTodosLosPerfiles.Should().BeTrue();
        }

        await CambiarPlazoAsync(_tenantA, 30, 30);
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(1, 30));
    }

    [Fact]
    public async Task Como_runtime_un_Tenant_no_lee_ni_sube_la_generacion_de_otro()
    {
        using (var ambito = _arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

            (await GeneracionesAsync(contexto, _tenantA)).Should().Equal(new[] { 0 }, "control positivo: el Tenant A ve la suya");
            (await GeneracionesAsync(contexto, _tenantB)).Should().BeEmpty(
                "sin el filtro de EF, la RLS oculta igualmente la fila del Tenant B al Tenant A");

            var filas = await contexto.ParametrosSistema.IgnoreQueryFilters()
                .Where(p => p.TenantId == _tenantB)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.GeneracionPoliticaExtension, p => p.GeneracionPoliticaExtension + 1));
            filas.Should().Be(0, "el Tenant A no sube la generación del Tenant B");
        }

        (await LeerAsync(_tenantB))!.Generacion.Should().Be(7);
    }

    [Fact]
    public async Task Acortar_el_plazo_sube_la_generacion_en_la_base_y_ampliarlo_no()
    {
        await CambiarPlazoAsync(_tenantA, 20, 25);
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(0, 25), "ampliar el plazo no la sube");
        await CambiarPlazoAsync(_tenantA, 25, 25);
        (await LeerAsync(_tenantA))!.Generacion.Should().Be(0, "dejarlo igual no la sube");

        await CambiarPlazoAsync(_tenantA, 25, 10);
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(1, 10), "acortarlo la sube");
        await CambiarPlazoAsync(_tenantA, 10, 30);
        (await LeerAsync(_tenantA))!.Generacion.Should().Be(1, "volver a ampliarlo no la baja");

        (await LeerAsync(_tenantB))!.Generacion.Should().Be(7, "la del otro Tenant propietario no se mueve");
    }

    /// <summary>
    /// Una copia de la fila rastreada antes de la subida (el contexto de un circuito de Blazor vive todo el circuito) se
    /// guarda después con la generación vieja marcada como cambiada. La base conserva la subida: la persistencia no
    /// escribe nunca esa columna desde la entidad. Sin esa exclusión, el guardado escribiría 0 y revivirían los tokens.
    /// </summary>
    [Fact]
    public async Task Guardar_una_copia_rastreada_anterior_a_la_subida_no_baja_la_generacion()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();

        ParametroSistema copia;
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            copia = await new ParametroSistemaRepository(contexto).ObtenerAsync();
        copia.GeneracionPoliticaExtension.Should().Be(0);

        await CambiarPlazoAsync(_tenantA, 20, 10);
        (await LeerAsync(_tenantA))!.Generacion.Should().Be(1);

        using (AmbitoTenantExplicito.Establecer(_tenantA))
        {
            copia.Actualizar(45, 20);
            contexto.Entry(copia).Property(p => p.GeneracionPoliticaExtension).IsModified = true;
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_tenantA))!.Generacion.Should().Be(1, "guardar la copia vieja no baja la generación");
        using (var otro = _arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(_tenantA))
            (await otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>().ParametrosSistema.SingleAsync())
                .UmbralAmbarDias.Should().Be(45, "control positivo: el resto del guardado sí se escribió");
    }

    /// <summary>
    /// Dos cambios del plazo a la vez, partiendo de 20: el segundo espera el bloqueo de fila del primero, compara con el
    /// plazo que este confirma y suma sobre su generación. Dos acortamientos suben dos (con la suma en memoria de antes,
    /// los dos habrían escrito la misma). Una ampliación también bloquea la fila: el cambio que llega detrás acorta
    /// respecto de lo que ella confirma y sube; si la sentencia solo bloqueara al acortar, compararía con el 20 de
    /// antes, no subiría nada y el plazo bajaría de 30 a 25 con los tokens emitidos a 30 vivos.
    /// </summary>
    [Theory]
    [InlineData(10, 5, 2)]
    [InlineData(30, 25, 1)]
    public async Task Dos_cambios_del_plazo_a_la_vez_no_pierden_ninguna_subida(int primerPlazo, int segundoPlazo, int generacionFinal)
    {
        var bloqueada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var primero = Task.Run(async () =>
        {
            using var ambito = _arnes.Servicios.CreateScope();
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var repositorio = new ParametroSistemaRepository(contexto);
            using var _ = AmbitoTenantExplicito.Establecer(_tenantA);
            return await new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                (await repositorio.SubirGeneracionPoliticaExtensionSiAcortaAsync(primerPlazo, ct)).Should().BeTrue();
                bloqueada.TrySetResult();
                await soltar.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
                var parametros = await repositorio.ObtenerAsync(ct);
                parametros.ActualizarSeguridadAcceso(primerPlazo, exigeSegundoFactorTodosLosPerfiles: false);
                await contexto.SaveChangesAsync(ct);
                return Result.Exito();
            });
        });

        await bloqueada.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // Para probar dos escrituras válidas, el segundo comando espera el valor que confirma el primero.
        var segundo = Task.Run(() => CambiarPlazoAsync(_tenantA, primerPlazo, segundoPlazo));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        segundo.IsCompleted.Should().BeFalse("el segundo espera el bloqueo de fila que dejó la sentencia del primero");

        soltar.SetResult();
        (await primero).EsExitoso.Should().BeTrue();
        await segundo.WaitAsync(TimeSpan.FromSeconds(30));

        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(generacionFinal, segundoPlazo),
            "no se pierde ninguna subida");
    }

    [Fact]
    public async Task El_bloqueo_no_admite_una_edicion_pendiente_de_otro_ajuste_en_el_circuito()
    {
        using var ambito = _arnes.Servicios.CreateScope();
        using var _ = AmbitoTenantExplicito.Establecer(_tenantA);
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var repositorio = new ParametroSistemaRepository(contexto);
        var fila = await repositorio.ObtenerAsync();
        fila.ActualizarSeguridadAcceso(null, true);

        Func<Task> bloquear = () => repositorio.SubirGeneracionPoliticaExtensionSiAcortaAsync(10);
        await bloquear.Should().ThrowAsync<InvalidOperationException>().WithMessage("*ajustes pendientes*");
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(0, 20));
    }

    [Fact]
    public async Task Un_plazo_obsoleto_no_sobrescribe_ni_suma_una_generacion()
    {
        await CambiarPlazoAsync(_tenantA, 20, 15);

        var resultado = await GuardarAsync(_tenantA, new(new(20, 5), null));

        resultado.Error.Should().Be(ActualizarSeguridadAccesoCommandHandler.Conflicto);
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(1, 15));
    }

    [Fact]
    public async Task El_segundo_factor_no_deshace_el_acortamiento_que_se_confirmo_despues_de_abrir_la_tarjeta()
    {
        var cambio = new ActualizarSeguridadAccesoCommand(null, new(false, true));
        await CambiarPlazoAsync(_tenantA, 20, 10);

        (await GuardarAsync(_tenantA, cambio)).EsExitoso.Should().BeTrue();
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(1, 10));
        (await GuardarAsync(_tenantA, cambio)).Error.Should().Be(ActualizarSeguridadAccesoCommandHandler.Conflicto);
        (await GuardarAsync(_tenantA, new(null, new(true, false)))).EsExitoso.Should().BeTrue();
        (await LeerAsync(_tenantA)).Should().Be(new PoliticaExtensionVigente(1, 10));
    }

    private async Task CambiarPlazoAsync(Guid tenant, int visto, int minutos)
    {
        var resultado = await GuardarAsync(tenant, new(new(visto, minutos), null));
        resultado.EsExitoso.Should().BeTrue();
    }

    /// <summary>
    /// El comando real, <see cref="ActualizarSeguridadAccesoCommandHandler"/>, con el repositorio, la unidad de trabajo y
    /// la transacción de producción sobre el mismo contexto de <c>cae_app_runtime</c>. Solo la autoridad es un doble: se
    /// prueba aparte (SeguridadAccesoTests) y exigiría sembrar la cuenta del Administrador del Tenant.
    /// </summary>
    private async Task<Result> GuardarAsync(Guid tenant, ActualizarSeguridadAccesoCommand comando)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var proveedor = ambito.ServiceProvider;
        var contexto = proveedor.GetRequiredService<CaeManagerDbContext>();
        using var _ = AmbitoTenantExplicito.Establecer(tenant);

        var manejador = new ActualizarSeguridadAccesoCommandHandler(
            proveedor.GetRequiredService<ITenantActual>(),
            new CurrentUserServiceFalso(usuarioId: Guid.NewGuid()),
            new AdministradorDeCualquierTenant(),
            proveedor.GetRequiredService<ITenantsQueryContext>(),
            new ParametroSistemaRepository(contexto),
            contexto,
            new TransaccionDeComando(contexto));

        return await manejador.Handle(comando, CancellationToken.None);
    }

    private sealed class AdministradorDeCualquierTenant : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private async Task<PoliticaExtensionVigente?> LeerAsync(Guid tenantPropietario)
    {
        using var ambito = _arnes.Servicios.CreateScope();
        var lector = new GeneracionPoliticaExtension(
            ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>(), NullLogger<GeneracionPoliticaExtension>.Instance);
        return await lector.LeerAsync(tenantPropietario);
    }

    private static Task<List<int>> GeneracionesAsync(CaeManagerDbContext contexto, Guid tenant) =>
        contexto.ParametrosSistema.IgnoreQueryFilters()
            .Where(p => p.TenantId == tenant)
            .Select(p => p.GeneracionPoliticaExtension)
            .ToListAsync();

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }
}
