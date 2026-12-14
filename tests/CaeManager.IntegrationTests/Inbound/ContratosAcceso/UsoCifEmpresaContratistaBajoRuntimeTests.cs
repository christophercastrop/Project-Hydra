using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.ContratosAcceso;

/// <summary>
/// DECISION_LOG 2026-12-05: <see cref="UsoCifEmpresaContratistaEnBase"/> bajo <c>cae_app_runtime</c> con contexto firmado.
/// El criterio se traduce a SQL (contrato vinculado y no finalizado de la Empresa contratista) y solo ve los contratos del
/// Tenant activo: un contrato vinculado y activo de otro Tenant no bloquea nada aquí, y sí en su propio Tenant.
/// </summary>
public class UsoCifEmpresaContratistaBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _propietario = new("Tenant propietario del contrato");
    private readonly Tenant _ajeno = new("Tenant propietario ajeno");
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _administradorAjeno = Guid.NewGuid();
    private Guid _contratistaVinculada;
    private Guid _contratistaFinalizada;
    private Guid _contratistaSinVincular;
    private Guid _contratoSinVincular;
    private Guid _contratistaAjena;
    private Guid _contratistaPendiente;
    private Guid _contratistaSuspendida;

    public async Task InitializeAsync()
    {
        var hoy = DiaDeNegocio.Hoy();
        await using (var contexto = Contexto(_propietario.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_propietario, _ajeno);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _administrador, _propietario.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _administradorAjeno, _ajeno.Id, roles[Roles.Administrador]);
            var cliente = Empresa.CrearComoCliente("Cliente empresarial titular", "B10380186", false, null, null);
            var vinculada = new Empresa("Empresa contratista vinculada", "B10380194");
            var finalizada = new Empresa("Empresa contratista con contrato finalizado", "B10380210");
            var sinVincular = new Empresa("Empresa contratista sin vincular", "B10380202");
            var pendiente = new Empresa("Empresa contratista pendiente de confirmar", "B10380244");
            var suspendida = new Empresa("Empresa contratista suspendida", "B10380921");
            contexto.Empresas.AddRange(cliente, vinculada, finalizada, sinVincular, pendiente, suspendida);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del titular");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();

            var activo = ContratoAcceso.Crear(cliente.Id, centro.Id, vinculada.Id, hoy.AddDays(-10), null, null);
            activo.VincularTenantContratista(Guid.NewGuid());
            var cerrado = ContratoAcceso.Crear(cliente.Id, centro.Id, finalizada.Id, hoy.AddDays(-30), null, null);
            cerrado.VincularTenantContratista(Guid.NewGuid());
            cerrado.Finalizar(hoy.AddDays(-1));
            var libre = ContratoAcceso.Crear(cliente.Id, centro.Id, sinVincular.Id, hoy.AddDays(-10), null, null);
            var porConfirmar = ContratoAcceso.Crear(cliente.Id, centro.Id, pendiente.Id, hoy.AddDays(-10), null, null, pendienteDeConfirmar: true);
            porConfirmar.VincularTenantContratista(Guid.NewGuid());
            var enSuspenso = ContratoAcceso.Crear(cliente.Id, centro.Id, suspendida.Id, hoy.AddDays(-10), null, null);
            enSuspenso.VincularTenantContratista(Guid.NewGuid());
            enSuspenso.Suspender();
            contexto.ContratosAcceso.AddRange(activo, cerrado, libre, porConfirmar, enSuspenso);
            await contexto.SaveChangesAsync();
            _contratistaVinculada = vinculada.Id;
            _contratistaFinalizada = finalizada.Id;
            _contratistaSinVincular = sinVincular.Id;
            _contratoSinVincular = libre.Id;
            _contratistaPendiente = pendiente.Id;
            _contratistaSuspendida = suspendida.Id;
        }
        await using (var contexto = Contexto(_ajeno.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial ajeno", "B10380186", false, null, null);
            var contratista = new Empresa("Empresa contratista ajena", "B10380194");
            contexto.Empresas.AddRange(cliente, contratista);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo ajeno");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var ajeno = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
            ajeno.VincularTenantContratista(Guid.NewGuid());
            contexto.ContratosAcceso.Add(ajeno);
            await contexto.SaveChangesAsync();
            _contratistaAjena = contratista.Id;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Bajo_runtime_bloquea_solo_el_contrato_vinculado_y_no_finalizado_del_Tenant_activo()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var puerto = new UsoCifEmpresaContratistaEnBase(contexto);

        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaVinculada)).Should().BeTrue("vinculado y Activo");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaPendiente)).Should().BeTrue("vinculado y Pendiente de confirmar");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaSuspendida)).Should().BeTrue("vinculado y Suspendido");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaFinalizada)).Should().BeFalse("vinculado pero Finalizado");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaSinVincular)).Should().BeFalse("Activo pero sin vincular");
        (await puerto.CifBloqueadoPorContratoVinculadoAsync(_contratistaAjena))
            .Should().BeFalse("el contrato vinculado y Activo de otro Tenant no se ve desde este");
    }

    [Fact]
    public async Task El_contrato_de_otro_Tenant_bloquea_en_su_propio_Tenant()
    {
        // Control positivo de la prueba de aislamiento: el mismo contrato sí bloquea desde su Tenant propietario.
        await using var contexto = Contexto(_ajeno.Id, _administradorAjeno);

        (await new UsoCifEmpresaContratistaEnBase(contexto).CifBloqueadoPorContratoVinculadoAsync(_contratistaAjena))
            .Should().BeTrue();
    }

    // ── El cambio de CIF y un vínculo concurrente (dos conexiones) ──────────────────────
    //
    // Aquí se aísla la función SQL. El adaptador bloquea antes la Empresa y compara el CIF confirmado
    // (VinculoContratoPorCifBajoRuntimeTests). La función en sí empieza bloqueando el contrato con FOR UPDATE y, en otra
    // sentencia, lee el CIF de su Empresa contratista. La segunda conexión reproduce esos dos pasos como propietario, sin la
    // función entera (línea Inbound, límites y traza no cambian nada del orden de los bloqueos).

    private const string CifNuevo = "B12345674";

    /// <summary>
    /// El cambio de CIF toma primero sus bloqueos; el vínculo que llega después espera a su COMMIT y entonces lee el CIF
    /// nuevo: nunca vincula por un CIF que ya no es el de la Empresa.
    /// </summary>
    [Fact]
    public async Task La_funcion_que_llega_durante_el_cambio_de_CIF_espera_al_COMMIT_y_lee_el_CIF_nuevo()
    {
        await using var contexto = Contexto(_propietario.Id, _administrador);
        var bloqueosTomados = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var cambio = new UsoCifEmpresaContratistaEnBase(contexto).EjecutarConContratosBloqueadosAsync(_contratistaSinVincular, async (bloqueado, ct) =>
        {
            bloqueado.Should().BeFalse("el contrato aún no está vinculado");
            var empresa = await contexto.Empresas.SingleAsync(e => e.Id == _contratistaSinVincular, ct);
            empresa.Actualizar(empresa.RazonSocial, CifNuevo, empresa.Cnae, empresa.ConvenioAplicable, empresa.EsActividadAnexoI);
            await contexto.SaveChangesAsync(ct);
            bloqueosTomados.SetResult();
            await soltar.Task;
            return Result.Exito();
        });
        await bloqueosTomados.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var vinculo = new NpgsqlConnection(_cadena);
        await vinculo.OpenAsync();
        await using var transaccion = await vinculo.BeginTransactionAsync();
        var bloqueoDelVinculo = Ejecutar(vinculo, transaccion,
            """SELECT 1 FROM "ContratosAcceso" WHERE "Id" = @contrato FOR UPDATE""", ("contrato", _contratoSinVincular));
        await using (var observadora = new NpgsqlConnection(_cadena))
        {
            await observadora.OpenAsync();
            await EsperarAQueEspereAOtraTransaccionAsync(observadora, vinculo.ProcessID, bloqueoDelVinculo);
        }

        soltar.SetResult();
        (await cambio).EsExitoso.Should().BeTrue();
        await bloqueoDelVinculo;

        await using (var leerCif = new NpgsqlCommand(
                         """
                         SELECT e."Cif" FROM "Empresas" e JOIN "ContratosAcceso" c ON c."EmpresaContratistaId" = e."Id" AND c."TenantId" = e."TenantId"
                          WHERE c."Id" = @contrato
                         """, vinculo, transaccion))
        {
            leerCif.Parameters.AddWithValue("contrato", _contratoSinVincular);
            ((string)(await leerCif.ExecuteScalarAsync())!).Should().Be(CifNuevo, "el vínculo lee el CIF que confirmó el cambio");
        }
        await transaccion.RollbackAsync();
    }

    /// <summary>
    /// Orden inverso: el vínculo bloqueó el contrato y lo vinculó sin confirmar aún. El cambio de CIF espera a su COMMIT y
    /// entonces, con una lectura posterior a los bloqueos, ve el contrato vinculado y no escribe.
    /// </summary>
    [Fact]
    public async Task Un_cambio_de_CIF_que_llega_durante_un_vinculo_espera_al_COMMIT_y_lo_ve()
    {
        await using var vinculo = new NpgsqlConnection(_cadena);
        await vinculo.OpenAsync();
        await using var transaccion = await vinculo.BeginTransactionAsync();
        await Ejecutar(vinculo, transaccion,
            """SELECT 1 FROM "ContratosAcceso" WHERE "Id" = @contrato FOR UPDATE""", ("contrato", _contratoSinVincular));
        await Ejecutar(vinculo, transaccion,
            """UPDATE "ContratosAcceso" SET "TenantContratistaId" = @tec, "Version" = gen_random_uuid() WHERE "Id" = @contrato""",
            ("contrato", _contratoSinVincular), ("tec", Guid.NewGuid()));

        await using var contexto = Contexto(_propietario.Id, _administrador);
        await contexto.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)contexto.Database.GetDbConnection()).ProcessID;
        bool? visto = null;
        var cambio = new UsoCifEmpresaContratistaEnBase(contexto).EjecutarConContratosBloqueadosAsync(_contratistaSinVincular, (bloqueado, _) =>
        {
            visto = bloqueado;
            return Task.FromResult(bloqueado ? Result.Fallo(Error.Crear("Prueba.Bloqueado", "Bloqueado")) : Result.Exito());
        });
        await using (var observadora = new NpgsqlConnection(_cadena))
        {
            await observadora.OpenAsync();
            await EsperarAQueEspereAOtraTransaccionAsync(observadora, pid, cambio);
        }
        visto.Should().BeNull("el cambio no comprueba nada hasta tener sus bloqueos");

        await transaccion.CommitAsync();
        (await cambio.WaitAsync(TimeSpan.FromSeconds(30))).EsFallido.Should().BeTrue();
        visto.Should().BeTrue("la comprobación, posterior a los bloqueos, ve el vínculo que confirmó mientras esperaba");
    }

    private static async Task Ejecutar(
        NpgsqlConnection conexion, NpgsqlTransaction transaccion, string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var orden = new NpgsqlCommand(sql, conexion, transaccion);
        foreach (var (nombre, valor) in parametros)
            orden.Parameters.AddWithValue(nombre, valor);
        await orden.ExecuteNonQueryAsync();
    }

    private static async Task EsperarAQueEspereAOtraTransaccionAsync(NpgsqlConnection observadora, int pid, Task esperando)
    {
        // Sondeo del catálogo, no un tiempo fijo: termina en cuanto la conexión espera a que la otra transacción confirme.
        var limite = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            if (esperando.IsCompleted)
            {
                await esperando; // propaga el error, si lo hubo
                throw new InvalidOperationException("Terminó sin esperar a la otra transacción: no la bloqueaba.");
            }
            await using (var espera = new NpgsqlCommand(
                             $"SELECT count(*) FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted AND pid = {pid}", observadora))
                if ((long)(await espera.ExecuteScalarAsync())! >= 1)
                    return;
            DateTime.UtcNow.Should().BeBefore(limite, "la conexión no llegó a esperar a la otra transacción");
            await Task.Delay(20);
        }
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Administrador",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuario is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                new CurrentUserServiceFalso(usuario.Value, Roles.Administrador, tenantOrigenId: tenantId), BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
