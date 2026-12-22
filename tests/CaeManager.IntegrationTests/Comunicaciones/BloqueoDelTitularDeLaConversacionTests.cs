using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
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
/// acabe en la cartera de otro Cliente empresarial es bloquear su fila desde que se comprueba el titular hasta que se confirma.
/// Que dos transacciones se esperen solo se puede medir en PostgreSQL.
/// </summary>
public class BloqueoDelTitularDeLaConversacionTests : IAsyncLifetime
{
    private static readonly TimeSpan Margen = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(30);

    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _titular = Guid.NewGuid();
    private readonly Guid _otroTitular = Guid.NewGuid();
    private Guid _hiloId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
        var hilo = new Conversacion("Documentación", _titular);
        _hiloId = hilo.Id;
        contexto.Add(hilo);
        await contexto.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Con_la_conversacion_bloqueada_una_reasignacion_espera_a_que_se_confirme_el_mensaje()
    {
        await using var registro = CrearContexto();
        await using var otraPersona = CrearContexto();
        var repositorio = new ConversacionRepository(registro);
        Task? reasignacion = null;

        var resultado = await new TransaccionDeComando(registro).EjecutarAsync(async ct =>
        {
            var hilo = await registro.Conversaciones.Include(c => c.Mensajes).SingleAsync(c => c.Id == _hiloId, ct);
            (await repositorio.BloquearSiConservaTitularAsync(hilo, ct)).Should().BeTrue();

            reasignacion = ReasignarAsync(otraPersona);
            (await Task.WhenAny(reasignacion, Task.Delay(Margen, ct))).Should().NotBe(reasignacion, "la fila está bloqueada");

            hilo.AgregarMensaje(DireccionMensaje.Saliente, CanalConversacion.Correo, "cae@ejemplo.es", "Hola", mensajeExternoId: "externo-1");
            repositorio.GuardarSoloLoAnadido(hilo);
            await registro.SaveChangesAsync(ct);
            reasignacion.IsCompleted.Should().BeFalse("espera hasta el final de la transacción, no hasta el final del guardado");
            return Result.Exito();
        });

        resultado.EsExitoso.Should().BeTrue();
        await reasignacion!.WaitAsync(Tope);
        await using var lectura = CrearContexto();
        (await lectura.Mensajes.SingleAsync()).ConversacionId.Should().Be(_hiloId);
        (await lectura.Conversaciones.SingleAsync(c => c.Id == _hiloId)).ClienteId
            .Should().Be(_otroTitular, "bloquearla no cambia su versión: la reasignación que esperaba no choca");
    }

    [Fact]
    public async Task Si_una_reasignacion_se_confirma_mientras_se_espera_el_bloqueo_no_se_concede()
    {
        await using var registro = CrearContexto();
        await using var otraPersona = CrearContexto();
        var hilo = await registro.Conversaciones.SingleAsync(c => c.Id == _hiloId);
        await using var reasignando = await otraPersona.Database.BeginTransactionAsync();
        await ReasignarAsync(otraPersona);

        await using var registrando = await registro.Database.BeginTransactionAsync();
        var bloqueo = new ConversacionRepository(registro).BloquearSiConservaTitularAsync(hilo);
        (await Task.WhenAny(bloqueo, Task.Delay(Margen))).Should().NotBe(bloqueo, "la otra transacción tiene la fila");
        await reasignando.CommitAsync();

        (await bloqueo.WaitAsync(Tope)).Should().BeFalse("la conversación ya es de otro titular");
    }

    [Fact]
    public async Task Sin_transaccion_no_se_puede_bloquear()
    {
        await using var contexto = CrearContexto();
        var hilo = await contexto.Conversaciones.SingleAsync(c => c.Id == _hiloId);

        var bloquear = () => new ConversacionRepository(contexto).BloquearSiConservaTitularAsync(hilo);

        await bloquear.Should().ThrowAsync<InvalidOperationException>("el bloqueo se soltaría al terminar la sentencia");
    }

    private async Task ReasignarAsync(CaeManagerDbContext contexto)
    {
        (await contexto.Conversaciones.SingleAsync(c => c.Id == _hiloId)).AsignarCliente(_otroTitular);
        await contexto.SaveChangesAsync();
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
