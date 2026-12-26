using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.Deteccion;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Commands.ActualizarLineaWhatsApp;
using CaeManager.Application.Integraciones.Commands.FijarResponsableBuzon;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Proveedor = CaeManager.IntegrationTests.Integraciones.AdjuntoRecibidoConCaracterNuloTests.Proveedor;

namespace CaeManager.IntegrationTests.Integraciones;

/// <summary>
/// El responsable del buzón <b>como <c>cae_app_runtime</c></b>, con los interceptores de sellado, de sesión RLS y de
/// concurrencia de producción, y con el directorio, las carteras y el <see cref="AlcanceDatosService"/> reales. Dos
/// Tenants propietarios con un buzón cada uno; la sesión es del primero. Lo que se mide: el buzón ajeno no se lee ni se
/// escribe por Id, la cuenta ajena no se puede nombrar, y la regla de elegibilidad da lo mismo con sesión que en la
/// ingesta, que corre sin usuario y solo con el Tenant del buzón. El control demuestra que, sin filtro global de EF, es
/// RLS quien oculta y bloquea. La siembra va como propietario de la base, porque no es lo que se mide. Con el mismo montaje
/// se miden la asignación en la ingesta de WhatsApp y la edición de su línea.
/// </summary>
public class FijarResponsableBuzonBajoRlsTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _administrador = Guid.NewGuid();
    private readonly Guid _gestorConCartera = Guid.NewGuid();
    private readonly Guid _gestorSinCartera = Guid.NewGuid();
    private readonly Guid _cuentaDePortal = Guid.NewGuid();
    private readonly Guid _gestorAjeno = Guid.NewGuid();

    private CaeManagerDbContext _propietario = null!;
    private TenantActualDeLaPeticion _tenantDeLaPeticion = null!;
    private Guid _tenantSesion;
    private Guid _tenantAjeno;
    private Guid _buzonPropio;
    private Guid _buzonSinDiscriminador;
    private Guid _buzonAjeno;
    private Guid _carteraPropia;
    private Guid _carteraAjena;

    public async Task InitializeAsync()
    {
        var tenantPorAmbito = new TenantActualPorAmbito();
        var opcionesPropietario = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantPorAmbito))
            .Options;
        _propietario = new CaeManagerDbContext(opcionesPropietario, new EphemeralDataProtectionProvider(), tenantPorAmbito);
        await _propietario.Database.MigrateAsync();

        var tenantSesion = new Tenant("Tenant propietario de la sesión");
        var tenantAjeno = new Tenant("Tenant propietario ajeno");
        _propietario.Tenants.AddRange(tenantSesion, tenantAjeno);
        await _propietario.SaveChangesAsync();
        _tenantSesion = tenantSesion.Id;
        _tenantAjeno = tenantAjeno.Id;
        _tenantDeLaPeticion = new TenantActualDeLaPeticion(_tenantSesion);

        var roles = await _propietario.Roles.AsNoTracking().ToDictionaryAsync(r => r.Name!, r => r.Id);
        void Cuenta(Guid id, Guid tenantId, string rol)
        {
            _propietario.Users.Add(new ApplicationUser
            {
                Id = id,
                TenantId = tenantId,
                UserName = $"{id:N}@caemanager.local",
                NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
                Email = $"{id:N}@caemanager.local",
                NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
                NombreCompleto = rol,
                EmailConfirmed = true,
                SecurityStamp = Guid.NewGuid().ToString(),
                ConcurrencyStamp = Guid.NewGuid().ToString(),
            });
            _propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roles[rol] });
        }

        Cuenta(_administrador, _tenantSesion, Roles.Administrador);
        Cuenta(_gestorConCartera, _tenantSesion, Roles.GestorCae);
        Cuenta(_gestorSinCartera, _tenantSesion, Roles.GestorCae);
        Cuenta(_cuentaDePortal, _tenantSesion, Roles.Cliente);
        Cuenta(_gestorAjeno, _tenantAjeno, Roles.GestorCae);
        await _propietario.SaveChangesAsync();

        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            var empresa = Empresa.CrearComoCliente("Montajes Springfield", "B12345674", false, null, null);
            _propietario.Empresas.Add(empresa);
            await _propietario.SaveChangesAsync();

            _carteraPropia = await SembrarCarteraAsync(_tenantSesion, _gestorConCartera);

            var buzon = new ConexionIntegracion("cae@ejemplo.test", "Buzón CAE", empresa.Id);
            _propietario.ConexionesIntegracion.Add(buzon);
            await _propietario.SaveChangesAsync();
            _buzonPropio = buzon.Id;

            var sinDiscriminador = Empresa.CrearComoSubcontrata("Transportes Shelbyville", null, "Estandar");
            _propietario.Empresas.Add(sinDiscriminador);
            await _propietario.SaveChangesAsync();

            var buzonSinDiscriminador = new ConexionIntegracion("contraparte@ejemplo.test", "Buzón de contraparte", sinDiscriminador.Id);
            _propietario.ConexionesIntegracion.Add(buzonSinDiscriminador);
            await _propietario.SaveChangesAsync();
            _buzonSinDiscriminador = buzonSinDiscriminador.Id;
        }

        using (AmbitoTenantExplicito.Establecer(_tenantAjeno))
        {
            _carteraAjena = await SembrarCarteraAsync(_tenantAjeno, _gestorAjeno);

            var buzon = new ConexionIntegracion("cae@ajeno.test", "Buzón ajeno");
            _propietario.ConexionesIntegracion.Add(buzon);
            await _propietario.SaveChangesAsync();
            _buzonAjeno = buzon.Id;
        }
    }

    public async Task DisposeAsync()
    {
        await _propietario.DisposeAsync();
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);
    }

    /// <summary>Control del instrumento: la conexión está de verdad bajo RLS y el buzón ajeno existe.</summary>
    [Fact]
    public async Task La_conexion_va_bajo_RLS_efectiva_y_el_buzon_ajeno_existe()
    {
        await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());

        (await runtime.ConexionesIntegracion.IgnoreQueryFilters().CountAsync(c => c.Id == _buzonAjeno)).Should().Be(0,
            "sin filtro global de EF, solo RLS puede ocultar el buzón del Tenant ajeno");
        (await runtime.ConexionesIntegracion.IgnoreQueryFilters().CountAsync(c => c.Id == _buzonPropio)).Should().Be(1,
            "control positivo: el buzón del Tenant de la sesión sí se ve");
        (await _propietario.ConexionesIntegracion.IgnoreQueryFilters().CountAsync(c => c.Id == _buzonAjeno)).Should().Be(1);
    }

    /// <summary>La barrera de escritura medida sin el repositorio ni el filtro global: un UPDATE por Id no toca la fila.</summary>
    [Fact]
    public async Task Un_UPDATE_por_Id_del_buzon_ajeno_no_afecta_a_ninguna_fila()
    {
        await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());

        (await runtime.ConexionesIntegracion.IgnoreQueryFilters()
                .Where(c => c.Id == _buzonAjeno)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ResponsableUsuarioId, _gestorConCartera)))
            .Should().Be(0);
        (await runtime.ConexionesIntegracion.IgnoreQueryFilters()
                .Where(c => c.Id == _buzonPropio)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ResponsableUsuarioId, _gestorConCartera)))
            .Should().Be(1, "control positivo: el mismo UPDATE sobre el buzón propio sí llega a la fila");

        (await LeerResponsableAsync(_buzonAjeno)).Should().BeNull();
    }

    [Fact]
    public async Task Fijar_por_Id_el_responsable_de_un_buzon_de_otro_Tenant_responde_no_encontrada_y_no_lo_cambia()
    {
        await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());

        var resultado = await Handler(runtime).Handle(
            new FijarResponsableBuzonCommand(_buzonAjeno, _gestorConCartera), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoEncontrada");
        (await LeerResponsableAsync(_buzonAjeno)).Should().BeNull();
    }

    /// <summary>Control positivo de la escritura, con la cartera y la cuenta leídas bajo RLS.</summary>
    [Fact]
    public async Task Un_Gestor_CAE_con_cartera_se_fija_y_se_persiste()
    {
        await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());

        var resultado = await Handler(runtime).Handle(
            new FijarResponsableBuzonCommand(_buzonPropio, _gestorConCartera), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Codigo : null);
        (await LeerResponsableAsync(_buzonPropio)).Should().Be(_gestorConCartera);
    }

    [Fact]
    public async Task Fijar_rechaza_la_cuenta_ajena_el_rol_de_portal_y_al_Gestor_CAE_sin_cartera()
    {
        foreach (var (cuenta, codigo) in new[]
                 {
                     (_gestorAjeno, "Integraciones.Buzon.ResponsableNoValido"),
                     (_cuentaDePortal, "Integraciones.Buzon.ResponsableSinGestion"),
                     (_gestorSinCartera, "Integraciones.Buzon.ResponsableSinCartera"),
                 })
        {
            await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());

            var resultado = await Handler(runtime).Handle(
                new FijarResponsableBuzonCommand(_buzonPropio, cuenta), CancellationToken.None);

            resultado.Error.Codigo.Should().Be(codigo);
        }

        (await LeerResponsableAsync(_buzonPropio)).Should().BeNull();
    }

    /// <summary>
    /// La ingesta no tiene usuario: la política de las carteras solo se abre por el Tenant propietario. Sin filtro
    /// global, la cartera ajena no se ve y la propia sí, y de ahí salen los cuatro desenlaces.
    /// </summary>
    [Fact]
    public async Task La_ingesta_sin_usuario_evalua_bajo_RLS_solo_con_el_Tenant_del_buzon()
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        var tenant = new TenantActualPorAmbito();
        await using var runtime = CrearRuntime(tenant, new CurrentUserServiceFalso());

        (await runtime.AsignacionesCartera.IgnoreQueryFilters().CountAsync(c => c.Id == _carteraAjena)).Should().Be(0);
        (await runtime.AsignacionesCartera.IgnoreQueryFilters().CountAsync(c => c.Id == _carteraPropia)).Should().Be(1);

        var buzon = await runtime.ConexionesIntegracion.SingleAsync(c => c.Id == _buzonPropio);
        var elegibilidad = Elegibilidad(runtime, tenant);

        (await elegibilidad.EvaluarAsync(_gestorConCartera, buzon, CancellationToken.None)).Should().BeNull();
        (await elegibilidad.EvaluarAsync(_gestorSinCartera, buzon, CancellationToken.None))
            .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
        (await elegibilidad.EvaluarAsync(_cuentaDePortal, buzon, CancellationToken.None))
            .Should().Be(MotivoResponsableNoElegible.RolSinGestion);
        (await elegibilidad.EvaluarAsync(_gestorAjeno, buzon, CancellationToken.None))
            .Should().Be(MotivoResponsableNoElegible.NoAlcanzable);
    }

    /// <summary>
    /// El alcance del Tenant entero solo incluye las Empresas con discriminador: con cartera universal y sin él, la
    /// ingesta deja la conversación sin asignar y fijarlo se rechaza. Administrador lo atiende por su rol.
    /// </summary>
    [Fact]
    public async Task Una_Empresa_sin_discriminador_queda_fuera_de_la_cartera_universal_al_ingerir_y_al_fijar()
    {
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            var tenant = new TenantActualPorAmbito();
            await using var sinUsuario = CrearRuntime(tenant, new CurrentUserServiceFalso());
            var buzon = await sinUsuario.ConexionesIntegracion.SingleAsync(c => c.Id == _buzonSinDiscriminador);
            var elegibilidad = Elegibilidad(sinUsuario, tenant);

            (await elegibilidad.EvaluarAsync(_gestorConCartera, buzon, CancellationToken.None))
                .Should().Be(MotivoResponsableNoElegible.SinCarteraSobreLaEmpresa);
            (await elegibilidad.EvaluarAsync(_administrador, buzon, CancellationToken.None)).Should().BeNull();
        }

        await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());
        var resultado = await Handler(runtime).Handle(
            new FijarResponsableBuzonCommand(_buzonSinDiscriminador, _gestorConCartera), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Integraciones.Buzon.ResponsableSinCartera");
        (await LeerResponsableAsync(_buzonSinDiscriminador)).Should().BeNull();
    }

    /// <summary>
    /// La ingesta de WhatsApp corre como la de correo: sin usuario y solo con el Tenant de la línea. Lee bajo RLS las cuentas y
    /// las carteras del grupo y asigna a quien puede atender al Cliente empresarial, aunque sea quien más carga tiene. El
    /// control positivo es ese mismo caso: si RLS no dejara leer las cuentas, tampoco él sería elegible.
    /// </summary>
    [Fact]
    public async Task La_ingesta_de_WhatsApp_sin_usuario_asigna_bajo_RLS_solo_a_quien_puede_atender()
    {
        Guid conElegible, sinElegibles;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            var clienteEmpresarial = await _propietario.ConexionesIntegracion.Where(c => c.Id == _buzonPropio)
                .Select(c => c.ClienteId).SingleAsync();
            conElegible = await SembrarLineaAsync("111", clienteEmpresarial, _gestorAjeno, _cuentaDePortal, _gestorSinCartera, _gestorConCartera);
            sinElegibles = await SembrarLineaAsync("222", clienteEmpresarial, _gestorAjeno, _cuentaDePortal, _gestorSinCartera);
            _propietario.Conversaciones.Add(Conversacion.CrearWhatsApp("+34600000099", conElegible, null, _gestorConCartera));
            await _propietario.SaveChangesAsync();
        }

        (await IngerirPorWhatsAppAsync(conElegible, "111")).Should().Be(_gestorConCartera);
        (await IngerirPorWhatsAppAsync(sinElegibles, "222")).Should().BeNull("nadie del grupo puede atenderla y el mensaje entra igual");
    }

    /// <summary>
    /// La cuenta de un Operador CAE externo no es del Tenant de la línea: sin usuario en el contexto, RLS solo la deja leer por
    /// su delegación. Con ella vigente y cartera sobre el Tenant entero atiende, también una conversación sin Cliente
    /// empresarial; desactivada la delegación, no. El Gestor CAE propio sin cartera no atiende ninguna de las dos.
    /// </summary>
    [Fact]
    public async Task La_ingesta_de_WhatsApp_sin_usuario_asigna_bajo_RLS_a_un_Gestor_CAE_de_un_Operador_CAE_externo_con_delegacion_vigente()
    {
        var (externo, delegacion) = await SembrarGestorDeOperadorExternoAsync();
        Guid conCliente, sinCliente, trasDesactivarla;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
        {
            var clienteEmpresarial = await _propietario.ConexionesIntegracion.Where(c => c.Id == _buzonPropio)
                .Select(c => c.ClienteId).SingleAsync();
            conCliente = await SembrarLineaAsync("444", clienteEmpresarial, _gestorSinCartera, externo);
            sinCliente = await SembrarLineaAsync("555", null, _gestorSinCartera, externo);
            trasDesactivarla = await SembrarLineaAsync("666", null, _gestorSinCartera, externo);
        }

        (await IngerirPorWhatsAppAsync(conCliente, "444")).Should().Be(externo);
        (await IngerirPorWhatsAppAsync(sinCliente, "555")).Should().Be(externo);

        delegacion.Desactivar();
        await _propietario.SaveChangesAsync();
        (await IngerirPorWhatsAppAsync(trasDesactivarla, "666")).Should().BeNull();
    }

    /// <summary>Entre elegir al Gestor CAE y guardar se analiza el mensaje: su Asignación de Cartera se retira justo ahí.</summary>
    [Fact]
    public async Task La_ingesta_de_WhatsApp_no_asigna_a_quien_perdio_su_cartera_despues_de_elegirlo()
    {
        var conexion = await SembrarLineaDelGestorConCarteraAsync("777");

        var asignada = await IngerirPorWhatsAppAsync(conexion, "777", alAnalizar: async () =>
            (await _propietario.AsignacionesCartera.IgnoreQueryFilters().Where(c => c.Id == _carteraPropia)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Estado, EstadoAsignacion.Suspendida))).Should().Be(1, "control"));

        asignada.Should().BeNull("al guardar ya no podía atenderla, y el mensaje entra igual");
    }

    /// <summary>
    /// Con la conversación escrita y sin confirmar, quien va a retirar el acceso espera por otra conexión del runtime: por la fila
    /// de la Asignación de Cartera o por el candado de la cuenta, que es el que toma quien la desactiva o le cambia el rol.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retirar_el_acceso_espera_a_que_se_confirme_la_conversacion_que_se_asigna(bool porLaCuenta)
    {
        var conexion = await SembrarLineaDelGestorConCarteraAsync("888");
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        await using var otro = CrearRuntime(new TenantActualPorAmbito(), new CurrentUserServiceFalso());
        Task? retirada = null;

        var asignada = await IngerirPorWhatsAppAsync(conexion, "888", delante: new AlGuardarLaPrimeraVez(async runtime =>
        {
            retirada = RetirarAsync(otro, porLaCuenta);
            await EsperarBloqueadoPorAsync(runtime, retirada);
        }));

        asignada.Should().Be(_gestorConCartera);
        retirada.Should().NotBeNull("control: la conversación se guardó por la transacción que retiene");
        await retirada!.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<Guid> SembrarLineaDelGestorConCarteraAsync(string phoneNumberId)
    {
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        return await SembrarLineaAsync(phoneNumberId, null, _gestorConCartera);
    }

    private async Task RetirarAsync(CaeManagerDbContext runtime, bool porLaCuenta)
    {
        await using var transaccion = await runtime.Database.BeginTransactionAsync();
        if (porLaCuenta)
            await new BloqueoCarteraUsuario(runtime).BloquearExclusivoAsync(_gestorConCartera);
        else
            (await runtime.AsignacionesCartera.Where(c => c.Id == _carteraPropia)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.Estado, EstadoAsignacion.Suspendida))).Should().Be(1, "control: el runtime ve la fila");
        await transaccion.CommitAsync();
    }

    private async Task EsperarBloqueadoPorAsync(CaeManagerDbContext quienRetiene, Task quienEspera)
    {
        var retiene = ((NpgsqlConnection)quienRetiene.Database.GetDbConnection()).ProcessID;
        await using var observador = new NpgsqlConnection(_cadenaConexion);
        await observador.OpenAsync();
        for (var limite = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < limite && !quienEspera.IsCompleted; await Task.Delay(25))
        {
            await using var consulta = new NpgsqlCommand(
                "SELECT count(*)::int FROM pg_stat_activity WHERE @retiene = ANY(pg_blocking_pids(pid))", observador);
            consulta.Parameters.AddWithValue("retiene", retiene);
            if ((int)(await consulta.ExecuteScalarAsync())! > 0) return;
        }

        if (quienEspera.IsFaulted) await quienEspera;
        throw new Xunit.Sdk.XunitException("La retirada no esperó a la transacción que asigna la conversación.");
    }

    /// <summary>Solo el primer guardado: es el de la conversación; el del evento va después y ya no retiene nada.</summary>
    private sealed class AlGuardarLaPrimeraVez(Func<CaeManagerDbContext, Task> accion) : SaveChangesInterceptor
    {
        private bool _hecho;

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (!_hecho)
            {
                _hecho = true;
                await accion((CaeManagerDbContext)eventData.Context!);
            }
            return result;
        }
    }

    private sealed class AnalisisQue(Func<Task>? accion) : IAlertaCriticaService
    {
        public Task ProcesarAsync(Mensaje mensaje, CancellationToken cancellationToken) => accion?.Invoke() ?? Task.CompletedTask;
    }

    private async Task<(Guid Gestor, DelegacionTenant Delegacion)> SembrarGestorDeOperadorExternoAsync()
    {
        var operador = new Tenant("Operador CAE externo de prueba");
        _propietario.Tenants.Add(operador);
        await _propietario.SaveChangesAsync();

        var gestor = Guid.NewGuid();
        var rol = await _propietario.Roles.AsNoTracking().Where(r => r.Name == Roles.GestorCae).Select(r => r.Id).SingleAsync();
        _propietario.Users.Add(new ApplicationUser
        {
            Id = gestor,
            TenantId = operador.Id,
            UserName = $"{gestor:N}@caemanager.local",
            NormalizedUserName = $"{gestor:N}@CAEMANAGER.LOCAL",
            Email = $"{gestor:N}@caemanager.local",
            NormalizedEmail = $"{gestor:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Gestor CAE del Operador CAE externo",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        _propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = gestor, RoleId = rol });
        var delegacion = new DelegacionTenant(operador.Id, _tenantSesion);
        _propietario.DelegacionesTenant.Add(delegacion);
        _propietario.AsignacionesOperadorDelegadoConRevocadas.Add(new AsignacionOperadorDelegado(delegacion.Id, gestor, Roles.GestorCae));
        await _propietario.SaveChangesAsync();

        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(
            _tenantSesion, operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, ahora, null, ahora);
        OperacionExternaAmparada.Agregar(_propietario, operacion, delegacion);
        _propietario.AsignacionesCartera.Add(AsignacionCartera.Externa(
            operacion, gestor, Roles.GestorCae, AmbitoAsignacion.Universal, ahora, null, ahora));
        await _propietario.SaveChangesAsync();
        return (gestor, delegacion);
    }

    /// <summary>
    /// Los datos que cambian son de la línea, que no lleva versión; la que se compara y se renueva es la de su conexión. Cada
    /// edición conserva a quien ya estaba y añade a alguien distinto: ninguna toca una fila de la otra, así que solo pueden
    /// chocar por esa versión.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_segunda_edicion_de_una_linea_de_WhatsApp_con_la_version_antigua_no_se_guarda(bool aLaVez)
    {
        Guid conexionId;
        using (AmbitoTenantExplicito.Establecer(_tenantSesion))
            conexionId = await SembrarLineaAsync("333", null, _gestorSinCartera);
        var versionDePartida = await _propietario.ConexionesIntegracion.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Id == conexionId).Select(c => c.Version).SingleAsync();

        async Task PrimeraAsync()
        {
            await using var otro = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());
            (await EditarLineaAsync(otro, conexionId, versionDePartida, _gestorConCartera)).EsExitoso.Should().BeTrue();
        }

        if (aLaVez)
        {
            await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador(), new AntesDeGuardar(PrimeraAsync));
            await FluentActions.Awaiting(() => EditarLineaAsync(runtime, conexionId, versionDePartida, _administrador))
                .Should().ThrowAsync<DbUpdateConcurrencyException>("ConcurrenciaBehavior la traduce al mismo conflicto");
        }
        else
        {
            await PrimeraAsync();
            await using var runtime = CrearRuntime(_tenantDeLaPeticion, ActorAdministrador());
            (await EditarLineaAsync(runtime, conexionId, versionDePartida, _administrador))
                .Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        }

        (await _propietario.LineasWhatsApp.IgnoreQueryFilters().AsNoTracking().Where(l => l.ConexionIntegracionId == conexionId)
                .SelectMany(l => l.MiembrosPool).Select(m => m.UsuarioId).ToListAsync())
            .Should().BeEquivalentTo([_gestorSinCartera, _gestorConCartera]);
    }

    /// <summary>Conserva a quien sembró la prueba y añade a <paramref name="nuevo"/>.</summary>
    private async Task<Result> EditarLineaAsync(CaeManagerDbContext runtime, Guid conexionId, Guid version, Guid nuevo)
    {
        var lineaId = await runtime.LineasWhatsApp.AsNoTracking()
            .Where(l => l.ConexionIntegracionId == conexionId).Select(l => l.Id).SingleAsync();
        var directorio = Proveedor.De<IDirectorioUsuariosService>(new()
        {
            [nameof(IDirectorioUsuariosService.EsVisibleEnTenantActualAsync)] = Task.FromResult(true),
        });
        return await new ActualizarLineaWhatsAppCommandHandler(
                new LineaWhatsAppRepository(runtime), new ConexionIntegracionRepository(runtime), directorio, ActorAdministrador(), runtime)
            .Handle(
                new ActualizarLineaWhatsAppCommand(
                    lineaId, version, null, ModoAsignacionLinea.PoolInbound, null, [_gestorSinCartera, nuevo], null),
                CancellationToken.None);
    }

    private async Task<Guid> SembrarLineaAsync(string phoneNumberId, Guid? clienteEmpresarial, params Guid[] grupo)
    {
        var numero = $"+34600000{phoneNumberId}";
        var conexion = new ConexionIntegracion(numero, $"Línea {phoneNumberId}", clienteEmpresarial, ProveedorIntegracion.WhatsApp);
        var linea = new LineaWhatsApp(conexion.Id, phoneNumberId, "waba-1", numero, "token", ModoAsignacionLinea.PoolInbound);
        linea.ReemplazarMiembrosPool(grupo);
        _propietario.AddRange(conexion, linea);
        await _propietario.SaveChangesAsync();
        return conexion.Id;
    }

    /// <summary>A quién quedó asignada la conversación que abre un mensaje nuevo por esa línea.</summary>
    private async Task<Guid?> IngerirPorWhatsAppAsync(
        Guid conexionId, string phoneNumberId, Func<Task>? alAnalizar = null, params IInterceptor[] delante)
    {
        const string telefono = "+34600000001";
        using var ambito = AmbitoTenantExplicito.Establecer(_tenantSesion);
        var tenant = new TenantActualPorAmbito();
        await using var runtime = CrearRuntime(tenant, new CurrentUserServiceFalso(), delante);
        var meta = Proveedor.De<IWhatsAppCloudApiClient>(new()
        {
            [nameof(IWhatsAppCloudApiClient.ExtraerNotificacion)] = new NotificacionWhatsAppDto(phoneNumberId,
                [new($"wamid.{phoneNumberId}", telefono, "Contacto", "text", "Hola", null, null, null, DateTime.UtcNow)], []),
        });
        var evento = new EventoWebhook(conexionId, "{}");

        var servicio = new IngestaWebhookWhatsAppService(
            new ConexionIntegracionRepository(runtime), new LineaWhatsAppRepository(runtime), new ConversacionRepository(runtime),
            new ContactoWhatsAppRepository(runtime), new EmpresaRepository(runtime), meta, Proveedor.De<IFileStorageService>(), runtime,
            new AnalisisQue(alAnalizar),
            NullLogger<IngestaWebhookWhatsAppService>.Instance,
            Proveedor.De<IIntencionConversacionService>(new() { ["ProcesarAsync"] = Task.CompletedTask }),
            runtime, new EventoWebhookRepository(runtime), Elegibilidad(runtime, tenant), Retenida(runtime, tenant), new TransaccionDeComando(runtime));
        await servicio.ProcesarAsync(evento, CancellationToken.None);
        evento.Estado.Should().Be(EstadoEventoWebhook.Completado);
        await runtime.SaveChangesAsync();

        return (await _propietario.Conversaciones.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(c => c.ConexionIntegracionId == conexionId && c.TelefonoContacto == telefono && c.Mensajes.Any()))
            .EjecutivoAsignadoId;
    }

    /// <summary>Otra operación que confirma cuando esta ya comparó la versión y todavía no ha escrito.</summary>
    private sealed class AntesDeGuardar(Func<Task> otraOperacion) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await otraOperacion();
            return result;
        }
    }

    private async Task<Guid> SembrarCarteraAsync(Guid tenantId, Guid usuarioId)
    {
        var ahora = DateTime.UtcNow;
        var raiz = AsignacionOperacion.Raiz(tenantId, ServicioCae.Outbound, ahora.AddDays(-2), ahora);
        var cartera = AsignacionCartera.Interna(raiz, usuarioId, AmbitoAsignacion.Universal, ahora.AddDays(-1), null, ahora);
        _propietario.AsignacionesOperacion.Add(raiz);
        _propietario.AsignacionesCartera.Add(cartera);
        await _propietario.SaveChangesAsync();
        return cartera.Id;
    }

    private CurrentUserServiceFalso ActorAdministrador() =>
        new(_administrador, Roles.Administrador, tenantOrigenId: _tenantSesion);

    private FijarResponsableBuzonCommandHandler Handler(CaeManagerDbContext runtime)
    {
        var actor = ActorAdministrador();
        return new FijarResponsableBuzonCommandHandler(
            new ConexionIntegracionRepository(runtime),
            new AlcanceDatosService(runtime, actor, _tenantDeLaPeticion, new SesionPrivilegiadaAusente()),
            Elegibilidad(runtime, _tenantDeLaPeticion), actor, runtime,
            new TransaccionDeComando(runtime), new BloqueoCarteraUsuario(runtime));
    }

    internal static ResponsableBuzonElegible Elegibilidad(CaeManagerDbContext runtime, ITenantActual tenant)
    {
        var directorio = new DirectorioUsuariosTenant(null!, runtime, tenant, new PuertaAccesoDatos(), runtime, null!);
        return new ResponsableBuzonElegible(directorio, directorio, runtime, runtime, runtime, tenant);
    }

    /// <summary>La misma regla con el bloqueo real, sin sesión: la cuenta es la de quien va a atender.</summary>
    internal static ElegibilidadRetenida Retenida(CaeManagerDbContext runtime, ITenantActual tenant) => new(
        new DirectorioUsuariosTenant(null!, runtime, tenant, new PuertaAccesoDatos(), runtime, null!),
        new BloqueoAccesoEfectivo(runtime, tenant, new CurrentUserServiceFalso(), new SesionPrivilegiadaAusente(), new BloqueoCarteraUsuario(runtime)),
        Elegibilidad(runtime, tenant));

    private Task<Guid?> LeerResponsableAsync(Guid conexionId) =>
        _propietario.ConexionesIntegracion.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Id == conexionId).Select(c => c.ResponsableUsuarioId).SingleAsync();

    private CaeManagerDbContext CrearRuntime(ITenantActual tenant, ICurrentUserService usuario, params IInterceptor[] delante)
    {
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion))
            .AddInterceptors(delante)
            .AddInterceptors(
                new TenantSelladoInterceptor(tenant),
                new TenantRlsConnectionInterceptor(tenant, new SinClienteActivo(), usuario, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor())
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>Como el <c>TenantActual</c> real: primero el ámbito explícito, luego el Tenant de la sesión.</summary>
    private sealed class TenantActualDeLaPeticion(Guid tenantDeLaSesion) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantDeLaSesion;
    }

    private sealed class SinClienteActivo : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }

    private sealed class SesionPrivilegiadaAusente : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(null);
    }
}
