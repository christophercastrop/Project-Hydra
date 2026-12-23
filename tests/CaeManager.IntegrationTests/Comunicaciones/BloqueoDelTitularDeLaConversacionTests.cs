using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Comunicaciones;

/// <summary>
/// El último intento de registrar un correo ya enviado no compara la versión de la conversación. Lo que impide que el mensaje
/// acabe en la cartera de otro Cliente empresarial es bloquear su fila desde que se comprueba el titular hasta que se confirma, y
/// renovar su versión: la reasignación que espera el bloqueo, o que se cargó antes, choca al guardarse.
/// Que dos transacciones se esperen solo se puede medir en PostgreSQL. Se mide como <c>cae_app_runtime</c>, con los interceptores
/// de sesión RLS, sellado y concurrencia y los reintentos de producción; la siembra va como propietario de la base.
/// </summary>
public class BloqueoDelTitularDeLaConversacionTests : IAsyncLifetime
{
    private static readonly TimeSpan Margen = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(30);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _titular = Guid.NewGuid();
    private readonly Guid _otroTitular = Guid.NewGuid();
    private Guid _tenant;
    private Guid _hiloId;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await propietario.Database.MigrateAsync();

        var tenant = new Tenant("Tenant propietario de la conversación");
        propietario.Tenants.Add(tenant);
        await propietario.SaveChangesAsync();
        _tenant = tenant.Id;

        using var ambito = AmbitoTenantExplicito.Establecer(_tenant);
        var hilo = new Conversacion("Documentación", _titular);
        _hiloId = hilo.Id;
        propietario.Add(hilo);
        await propietario.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>La reasignación se guarda mientras la fila está bloqueada, o cuando el mensaje ya consta.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_reasignacion_cargada_antes_del_bloqueo_choca_y_el_mensaje_no_cambia_de_cartera(bool esperaElBloqueo)
    {
        await using var registro = CrearContexto();
        await using var otraPersona = CrearContexto();
        var repositorio = new ConversacionRepository(registro);
        (await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId)).AsignarCliente(_otroTitular);
        Task? reasignacion = null;

        var resultado = await new TransaccionDeComando(registro).EjecutarAsync(async ct =>
        {
            var hilo = await registro.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId, ct);
            (await repositorio.BloquearSiConservaTitularAsync(hilo, ct)).Should().BeTrue();

            if (esperaElBloqueo)
            {
                reasignacion = otraPersona.SaveChangesAsync(CancellationToken.None);
                (await Task.WhenAny(reasignacion, Task.Delay(Margen, ct))).Should().NotBe(reasignacion, "la fila está bloqueada");
            }

            hilo.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.es", "Hola", mensajeExternoId: "externo-1");
            repositorio.GuardarSoloLoAnadido(hilo);
            await registro.SaveChangesAsync(ct);
            if (esperaElBloqueo)
                reasignacion!.IsCompleted.Should().BeFalse("espera hasta el final de la transacción, no hasta el final del guardado");
            return Result.Exito();
        });

        resultado.EsExitoso.Should().BeTrue();
        var reasignar = () => (reasignacion ?? otraPersona.SaveChangesAsync()).WaitAsync(Tope);
        await reasignar.Should().ThrowAsync<DbUpdateConcurrencyException>("se decidió sin conocer el mensaje que ahora consta");
        await using var lectura = CrearContexto();
        (await lectura.Mensajes.SingleAsync()).ConversacionId.Should().Be(_hiloId);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ClienteId.Should().Be(_titular);
    }

    /// <summary>El resto del intento guarda con la versión que dejó el bloqueo: no choca consigo mismo.</summary>
    [Fact]
    public async Task Tras_el_bloqueo_la_conversacion_se_puede_guardar_en_la_misma_transaccion()
    {
        await using var registro = CrearContexto();
        var ejecutivo = Guid.NewGuid();

        var resultado = await new TransaccionDeComando(registro).EjecutarAsync(async ct =>
        {
            var hilo = await registro.Conversaciones.SingleAsync(c => c.Id == _hiloId, ct);
            (await new ConversacionRepository(registro).BloquearSiConservaTitularAsync(hilo, ct)).Should().BeTrue();
            hilo.Asignar(ejecutivo);
            await registro.SaveChangesAsync(ct);
            return Result.Exito();
        });

        resultado.EsExitoso.Should().BeTrue();
        await using var lectura = CrearContexto();
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).EjecutivoAsignadoId.Should().Be(ejecutivo);
    }

    [Fact]
    public async Task Si_una_reasignacion_se_confirma_mientras_se_espera_el_bloqueo_no_se_concede()
    {
        await using var registro = CrearContexto();
        await using var otraPersona = CrearContexto();
        var hilo = await registro.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        var escrita = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reasignacion = new TransaccionDeComando(otraPersona).EjecutarAsync(async ct =>
        {
            (await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId, ct)).AsignarCliente(_otroTitular);
            await otraPersona.SaveChangesAsync(ct);
            escrita.TrySetResult();
            await confirmar.Task.WaitAsync(Tope, ct);
            return Result.Exito();
        });
        await await Task.WhenAny(escrita.Task, reasignacion);

        bool? concedido = null;
        var bloqueo = new TransaccionDeComando(registro).EjecutarAsync(async ct =>
        {
            concedido = await new ConversacionRepository(registro).BloquearSiConservaTitularAsync(hilo, ct);
            return Result.Exito();
        });
        (await Task.WhenAny(bloqueo, Task.Delay(Margen))).Should().NotBe(bloqueo, "la otra transacción tiene la fila");
        confirmar.SetResult();

        (await reasignacion.WaitAsync(Tope)).EsExitoso.Should().BeTrue("control del instrumento");
        await bloqueo.WaitAsync(Tope);
        concedido.Should().BeFalse("la conversación ya es de otro titular");
    }

    /// <summary>
    /// Para un mensaje que ya salió de la propia conversación: espera a quien la está reasignando, se concede aunque haya cambiado
    /// de titular o esté cerrada, y lo que se lee después es lo confirmado.
    /// </summary>
    [Fact]
    public async Task El_bloqueo_por_Id_espera_a_la_reasignacion_y_despues_lee_lo_confirmado()
    {
        await using var registro = CrearContexto();
        await using var otraPersona = CrearContexto();
        var escrita = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var versionDeLaReasignacion = Guid.Empty;
        var reasignacion = new TransaccionDeComando(otraPersona).EjecutarAsync(async ct =>
        {
            var suya = await otraPersona.Conversaciones.SingleAsync(c => c.Id == _hiloId, ct);
            suya.AsignarCliente(_otroTitular);
            suya.CambiarEstado(EstadoConversacion.Cerrada, DateTime.UtcNow).EsExitoso.Should().BeTrue();
            await otraPersona.SaveChangesAsync(ct);
            versionDeLaReasignacion = suya.Version;
            escrita.TrySetResult();
            await confirmar.Task.WaitAsync(Tope, ct);
            return Result.Exito();
        });
        await await Task.WhenAny(escrita.Task, reasignacion);

        var intento = new TransaccionDeComando(registro).EjecutarAsync(async ct =>
        {
            var repositorio = new ConversacionRepository(registro);
            (await repositorio.BloquearYRenovarVersionAsync(_hiloId, ct)).Should().BeTrue();
            var hilo = await registro.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId, ct);
            hilo.ClienteId.Should().Be(_otroTitular, "se lee después de esperar");
            hilo.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.es", "Hola", mensajeExternoId: "externo-1");
            repositorio.GuardarSoloLoAnadido(hilo);
            await registro.SaveChangesAsync(ct);
            return Result.Exito();
        });
        (await Task.WhenAny(intento, Task.Delay(Margen))).Should().NotBe(intento, "la otra transacción tiene la fila");
        confirmar.SetResult();

        (await reasignacion.WaitAsync(Tope)).EsExitoso.Should().BeTrue("control del instrumento");
        (await intento.WaitAsync(Tope)).EsExitoso.Should().BeTrue("un mensaje ya enviado consta en la conversación de la que salió");
        await using var lectura = CrearContexto();
        (await lectura.Mensajes.SingleAsync()).ConversacionId.Should().Be(_hiloId);
        var guardada = await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        guardada.ClienteId.Should().Be(_otroTitular);
        guardada.Estado.Should().Be(EstadoConversacion.Cerrada);
        versionDeLaReasignacion.Should().NotBeEmpty("control del instrumento");
        guardada.Version.Should().NotBe(versionDeLaReasignacion, "quien cargó la conversación reasignada tiene que chocar: no conoce el mensaje");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_transaccion_no_se_puede_bloquear(bool porId)
    {
        await using var contexto = CrearContexto();
        var hilo = await contexto.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        var repositorio = new ConversacionRepository(contexto);

        var bloquear = () => porId ? repositorio.BloquearYRenovarVersionAsync(_hiloId) : repositorio.BloquearSiConservaTitularAsync(hilo);

        await bloquear.Should().ThrowAsync<InvalidOperationException>("el bloqueo se soltaría al terminar la sentencia");
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), tenantOrigenId: _tenant);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion), npgsql => npgsql.EnableRetryOnFailure())
            .AddInterceptors(
                new TenantRlsConnectionInterceptor(tenantActual, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new TenantSelladoInterceptor(tenantActual),
                new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
