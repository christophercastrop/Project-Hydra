using CaeManager.Application.Common;
using CaeManager.Application.Tenants;
using CaeManager.Application.Tenants.Queries.ObtenerDelegaciones;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Usuarios;

/// <summary>
/// La misma persona del Operador CAE externo, en el mismo Tenant beneficiario, tiene el mismo rol en
/// la columna Rol de <c>/usuarios</c> (<see cref="DirectorioUsuariosTenant.ObtenerRolesDeOperadoresDelegadosAsync"/>)
/// y en la lista de personas de <c>/delegaciones</c> (<see cref="ObtenerDelegacionesQuery"/> más
/// <see cref="TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario"/>, como lo combina
/// <c>Delegaciones.razor.cs</c>). Antes, un Administrador del Operador CAE externo salía «Gestor CAE» en
/// <c>/usuarios</c>, que pintaba el rol guardado en la cartera, y «Administrador» en <c>/delegaciones</c>
/// (deuda declarada en la PR #1550; decisión Chris 2026-10-20: el rol en las Empresas gestionadas es el
/// perfil de origen, con operación vigente del Tenant entero).
///
/// <para>
/// Con el cableado de producción (<see cref="ArnesDeArranqueRuntime"/>: <c>cae_app_runtime</c> y sus
/// interceptores), porque las dos lecturas cruzan Tenants y la coherencia que importa es la que deja la
/// RLS de <c>AsignacionesOperacion</c>, no la que parece en C#.
/// </para>
///
/// <para>
/// Escenario: el Operador CAE A opera la Empresa X entera, la Empresa Y acotada a un Cliente empresarial y
/// la Empresa Z con una operación ya caducada. Su Administradora (perfil de origen Administrador) está
/// delegada en las tres con el rol guardado «GestorCae»; su Gestora CAE, en X. La Plataforma P tiene una
/// ventana de Soporte TALVEG abierta sobre X, con una fila heredada que guarda «CoordinadorCae», para una persona cuyo perfil de
/// origen es Administrador, y además una operación Inbound del Tenant entero sobre X, que no cuenta en
/// Outbound (B-02a): el Soporte TALVEG se ve siempre en Consulta, y la fila de otra persona anterior a la ventana no
/// sale. En W, la misma ventana con una operación
/// Outbound del Tenant entero de P: tampoco sube. En V, la única operación del Tenant entero de A es Inbound,
/// y su Administradora delegada se ve con el rol guardado, no con el perfil de origen.
/// </para>
/// </summary>
public class RolDelOperadorDelegadoIgualEnUsuariosYDelegacionesBajoRlsTests : IAsyncLifetime
{
    private readonly UsuarioConmutable _sesion = new();
    private ArnesDeArranqueRuntime _arnes = null!;

    private readonly Guid _administradoraDeA = Guid.NewGuid();
    private readonly Guid _gestoraDeA = Guid.NewGuid();
    private readonly Guid _soporte = Guid.NewGuid();
    private readonly Guid _soporteAnterior = Guid.NewGuid();
    private Guid _operadorA, _plataforma, _empresaX, _empresaY, _empresaZ, _empresaV, _empresaW;

    public async Task InitializeAsync()
    {
        _arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, currentUserServicePersonalizado: _sesion);

        // La siembra va como propietario de las tablas: las asignaciones las crea el alta, no quien mira.
        await using var propietario = CrearContextoPropietario();

        var a = new Tenant("Operador A");
        var p = new Tenant("Plataforma P");
        var x = new Tenant("Empresa X");
        var y = new Tenant("Empresa Y");
        var z = new Tenant("Empresa Z");
        var v = new Tenant("Empresa V");
        var w = new Tenant("Empresa W");
        propietario.Tenants.AddRange(a, p, x, y, z, v, w);
        await propietario.SaveChangesAsync();
        (_operadorA, _plataforma, _empresaX, _empresaY, _empresaZ) = (a.Id, p.Id, x.Id, y.Id, z.Id);
        (_empresaV, _empresaW) = (v.Id, w.Id);

        // Los roles los siembran las migraciones.
        var roles = await propietario.Roles.AsNoTracking().ToDictionaryAsync(r => r.Name!, r => r.Id);
        void Cuenta(Guid id, Guid tenantId, string alias, string rol)
        {
            propietario.Users.Add(CrearUsuario(id, tenantId, alias));
            propietario.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roles[rol] });
        }

        Cuenta(_administradoraDeA, _operadorA, "administradora.a", "Administrador");
        Cuenta(_gestoraDeA, _operadorA, "gestora.a", "GestorCae");
        Cuenta(_soporte, _plataforma, "soporte.p", "Administrador");
        Cuenta(_soporteAnterior, _plataforma, "soporte.anterior.p", "Administrador");
        await propietario.SaveChangesAsync();

        Guid clienteDeY;
        using (AmbitoTenantExplicito.Establecer(_empresaY))
        {
            var cliente = Empresa.CrearComoCliente("Cliente de Y S.A.", "B12345674", false, null, null);
            propietario.Empresas.Add(cliente);
            await propietario.SaveChangesAsync();
            clienteDeY = cliente.Id;
        }

        var ahora = DateTime.UtcNow;
        var desde = ahora.AddDays(-10);
        // Las delegaciones van antes que las operaciones: una operación externa solo autoriza amparada por la
        // DelegacionTenant de Operador CAE externo de la que nació (AmparoDeOrigen, PR #2237), y el origen se sella al
        // insertarla. Las de Soporte TALVEG no originan operaciones: la Inbound de la plataforma sobre X queda sin origen.
        var sobreX = new DelegacionTenant(_operadorA, _empresaX);
        var sobreY = new DelegacionTenant(_operadorA, _empresaY);
        var sobreZ = new DelegacionTenant(_operadorA, _empresaZ);
        var soporteSobreX = DelegacionTenant.ParaSoporte(_plataforma, _empresaX);
        soporteSobreX.ActivarParaSoporte("Incidencia de prueba", ahora.AddHours(2), ahora);
        var sobreV = new DelegacionTenant(_operadorA, _empresaV);
        var soporteSobreW = DelegacionTenant.ParaSoporte(_plataforma, _empresaW);
        soporteSobreW.ActivarParaSoporte("Incidencia de prueba en W", ahora.AddHours(2), ahora);
        // W: la operación Outbound del Tenant entero de P nace amparada por una DelegacionTenant de Operador CAE externo
        // de P sobre W, aparte de la de Soporte TALVEG: un estado de fixture que producción no genera (TALVEG no es por
        // defecto un Operador CAE). Sin origen, el amparo la excluiría por sí solo y el caso no
        // mediría la guarda de Soporte (revisión puente de la ronda 6 de la PR #2237).
        var operadorPSobreW = new DelegacionTenant(_plataforma, _empresaW);
        propietario.DelegacionesTenant.AddRange(sobreX, sobreY, sobreZ, soporteSobreX, sobreV, soporteSobreW, operadorPSobreW);
        using (AmbitoTenantExplicito.Establecer(_operadorA))
        {
            OperacionExternaAmparada.Agregar(propietario,
                AsignacionOperacion.Externa(_empresaX, _operadorA, ServicioCae.Outbound, AmbitoAsignacion.Universal, desde, null, ahora),
                sobreX);
            OperacionExternaAmparada.Agregar(propietario,
                AsignacionOperacion.Externa(
                    _empresaY, _operadorA, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteDeY), desde, null, ahora),
                sobreY);
            OperacionExternaAmparada.Agregar(propietario,
                AsignacionOperacion.Externa(
                    _empresaZ, _operadorA, ServicioCae.Outbound, AmbitoAsignacion.Universal, desde, ahora.AddDays(-1), ahora),
                sobreZ);
            propietario.AsignacionesOperacion.AddRange(
                // Otro servicio: IX_AsignacionesOperacion_DelegacionTotalVigente admite una sola operación vigente del
                // Tenant entero por propietario y servicio, y X ya tiene la Outbound de A. Desde B-02a
                // OperacionesDelTenantEntero solo cuenta Outbound, así que esta Inbound no rotula a nadie; el caso de
                // Soporte TALVEG con una operación Outbound entera vive en W.
                AsignacionOperacion.Externa(_empresaX, _plataforma, ServicioCae.Inbound, AmbitoAsignacion.Universal, desde, null, ahora));
            // W: Soporte TALVEG con una operación Outbound del Tenant entero de P, amparada; ni así sube a su perfil de origen.
            OperacionExternaAmparada.Agregar(propietario,
                AsignacionOperacion.Externa(_empresaW, _plataforma, ServicioCae.Outbound, AmbitoAsignacion.Universal, desde, null, ahora),
                operadorPSobreW);
            // V: la única operación del Tenant entero de A es Inbound, así que no rige el perfil de origen (B-02a).
            OperacionExternaAmparada.Agregar(propietario,
                AsignacionOperacion.Externa(_empresaV, _operadorA, ServicioCae.Inbound, AmbitoAsignacion.Universal, desde, null, ahora),
                sobreV);
        }
        await propietario.SaveChangesAsync();

        propietario.AsignacionesOperadorDelegadoConRevocadas.AddRange(
            new AsignacionOperadorDelegado(sobreX.Id, _administradoraDeA, "GestorCae"),
            new AsignacionOperadorDelegado(sobreX.Id, _gestoraDeA, "GestorCae"),
            new AsignacionOperadorDelegado(sobreY.Id, _administradoraDeA, "GestorCae"),
            new AsignacionOperadorDelegado(sobreZ.Id, _administradoraDeA, "GestorCae"),
            new AsignacionOperadorDelegado(soporteSobreX.Id, _soporte, "CoordinadorCae"),
            new AsignacionOperadorDelegado(sobreV.Id, _administradoraDeA, "GestorCae"),
            new AsignacionOperadorDelegado(soporteSobreW.Id, _soporte, "GestorCae"));
        var filaAnterior = new AsignacionOperadorDelegado(soporteSobreX.Id, _soporteAnterior, "GestorCae");
        propietario.AsignacionesOperadorDelegadoConRevocadas.Add(filaAnterior);
        propietario.Entry(filaAnterior).Property(f => f.CreadoEnUtc).CurrentValue = ahora.AddDays(-1);
        await propietario.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _arnes.DisposeAsync();

    private CaeManagerDbContext CrearContextoPropietario()
    {
        var tenantActual = new TenantActualPorAmbito();
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_arnes.CadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    [Fact]
    public async Task El_aviso_de_visitas_y_el_resumen_admiten_a_la_administradora_externa_con_operacion_Outbound_completa_y_vigente()
    {
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var directorio = new DirectorioUsuariosTenant(
            null!, contexto, new TenantActualPorAmbito(), new PuertaAccesoDatos(), contexto, _sesion);

        async Task<List<string>> LeerCorreosAsync()
        {
            var correos = new List<string>();
            await foreach (var correo in directorio.ObtenerCorreosParaResumenVencimientosAsync(CancellationToken.None))
                correos.Add(correo);
            return correos;
        }

        using (AmbitoTenantExplicito.Establecer(_empresaX))
        {
            (await directorio.ObtenerDestinatariosAvisoVisitasUrgentesAsync(CancellationToken.None))
                .Should().Equal(_administradoraDeA);

            (await LeerCorreosAsync()).Should().Equal("administradora.a@caemanager.local");
        }

        foreach (var empresa in new[] { _empresaY, _empresaZ, _empresaV, _empresaW })
        {
            using var tenant = AmbitoTenantExplicito.Establecer(empresa);
            (await directorio.ObtenerDestinatariosAvisoVisitasUrgentesAsync(CancellationToken.None)).Should().BeEmpty();
            (await LeerCorreosAsync()).Should().BeEmpty();
        }

        await using (var propietario = CrearContextoPropietario())
        {
            (await propietario.Tenants.SingleAsync(t => t.Id == _operadorA)).Suspender();
            await propietario.SaveChangesAsync();
        }

        using (AmbitoTenantExplicito.Establecer(_empresaX))
        {
            (await directorio.ObtenerDestinatariosAvisoVisitasUrgentesAsync(CancellationToken.None)).Should().BeEmpty();
            (await LeerCorreosAsync()).Should().BeEmpty();
        }
    }

    [Fact]
    public async Task Con_operacion_del_Tenant_entero_las_dos_pantallas_dicen_el_perfil_de_origen_y_Soporte_Consulta()
    {
        // Mirado por el Administrador de la propia Empresa X, que ve en /delegaciones todas las que la afectan.
        var (usuarios, delegaciones) = await LeerAsync(sesion: Guid.NewGuid(), tenantOrigen: _empresaX, tenantActivo: _empresaX);

        delegaciones.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [_administradoraDeA] = "Administrador",
            [_gestoraDeA] = "GestorCae",
            [_soporte] = "Consulta",
        }, "con operación vigente del Tenant entero rige el perfil de origen; Soporte TALVEG solo lee, guarde lo que guarde su fila");
        usuarios.Should().BeEquivalentTo(delegaciones,
            "la misma persona en el mismo Tenant beneficiario no puede ser «Gestor CAE» en /usuarios y «Administrador» en /delegaciones");
    }

    [Fact]
    public async Task Dentro_de_la_Empresa_gestionada_la_Gestora_del_Operador_ve_el_mismo_rol_en_las_dos_pantallas()
    {
        // La Gestora CAE de A, en el contexto delegado de X: /delegaciones solo trae las de su organización.
        var (usuarios, delegaciones) = await LeerAsync(sesion: _gestoraDeA, tenantOrigen: _operadorA, tenantActivo: _empresaX);

        delegaciones.Should().BeEquivalentTo(new Dictionary<Guid, string>
        {
            [_administradoraDeA] = "Administrador",
            [_gestoraDeA] = "GestorCae",
        });
        usuarios.Where(r => delegaciones.ContainsKey(r.Key)).Should().BeEquivalentTo(delegaciones);
        usuarios[_soporte].Should().Be("Consulta",
            "la RLS deja leer la operación de P sobre X por la posición de propietario, pero es Inbound y Soporte no sube");
    }

    [Fact]
    public async Task Soporte_TALVEG_no_sube_ni_con_una_operacion_Outbound_del_Tenant_entero()
    {
        var (usuarios, delegaciones) = await LeerAsync(sesion: Guid.NewGuid(), tenantOrigen: _empresaW, tenantActivo: _empresaW);

        delegaciones.Should().BeEquivalentTo(new Dictionary<Guid, string> { [_soporte] = "Consulta" },
            "la operación Outbound de P sobre W es del Tenant entero, y Soporte TALVEG solo lee, guarde lo que guarde su fila");
        usuarios.Should().BeEquivalentTo(delegaciones);
    }

    [Fact]
    public async Task Con_solo_una_operacion_Inbound_del_Tenant_entero_las_dos_pantallas_dicen_el_rol_guardado()
    {
        var (usuarios, delegaciones) = await LeerAsync(sesion: Guid.NewGuid(), tenantOrigen: _empresaV, tenantActivo: _empresaV);

        delegaciones.Should().BeEquivalentTo(new Dictionary<Guid, string> { [_administradoraDeA] = "GestorCae" },
            "la única operación del Tenant entero de A sobre V es Inbound, y en Outbound no rige el perfil de origen (B-02a)");
        usuarios.Should().BeEquivalentTo(delegaciones);
    }

    [Fact]
    public async Task Con_operacion_acotada_o_caducada_las_dos_pantallas_dicen_el_rol_guardado()
    {
        foreach (var empresa in new[] { _empresaY, _empresaZ })
        {
            var (usuarios, delegaciones) = await LeerAsync(sesion: Guid.NewGuid(), tenantOrigen: empresa, tenantActivo: empresa);

            delegaciones.Should().BeEquivalentTo(new Dictionary<Guid, string> { [_administradoraDeA] = "GestorCae" },
                "sin operación vigente del Tenant entero el perfil de origen no rige y se enseña el rol guardado");
            usuarios.Should().BeEquivalentTo(delegaciones);
        }

        // Desde el Operador CAE A en el contexto delegado de Y: la RLS le deja leer también su operación del Tenant
        // entero sobre X por la posición de operador, y esa no puede subir a nadie en Y.
        var (usuariosDesdeA, delegacionesDesdeA) = await LeerAsync(
            sesion: _administradoraDeA, tenantOrigen: _operadorA, tenantActivo: _empresaY);
        delegacionesDesdeA.Should().BeEquivalentTo(new Dictionary<Guid, string> { [_administradoraDeA] = "GestorCae" },
            "la operación entera de A sobre X no cuenta en Y, donde A solo opera un Cliente empresarial");
        usuariosDesdeA.Should().BeEquivalentTo(delegacionesDesdeA);
    }

    /// <summary>
    /// Las dos lecturas con la sesión dada. La de <c>/delegaciones</c> combina la consulta con el perfil de
    /// origen de cada persona igual que <c>Delegaciones.razor.cs</c> (<c>CargarNombresDeOperadoresAsync</c>):
    /// un rol de Identity por cuenta, el menor en orden ordinal si hubiera dos. Solo las delegaciones activas
    /// del Tenant activo, que son las que <c>/usuarios</c> lista.
    /// </summary>
    private async Task<(IReadOnlyDictionary<Guid, string> Usuarios, Dictionary<Guid, string> Delegaciones)> LeerAsync(
        Guid sesion, Guid tenantOrigen, Guid tenantActivo)
    {
        _sesion.UsuarioId = sesion;
        _sesion.Rol = "Administrador";
        _sesion.TenantOrigenId = tenantOrigen;

        // El arnés no registra el directorio (vive en el cableado de Web): se monta con el contexto de producción
        // del ámbito, que es el que conecta como cae_app_runtime. userManager va a null a propósito: este método
        // no lo toca, y si un día lo hiciera el test estalla en vez de pasar.
        await using var scope = _arnes.Servicios.CreateAsyncScope();
        var contexto = scope.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var directorio = new DirectorioUsuariosTenant(
            null!, contexto, new TenantActualPorAmbito(), new PuertaAccesoDatos(), contexto, _sesion);
        // Quién lee /delegaciones no es de lo que va este test (lo fija ObtenerDelegacionesQueryTests en Application):
        // la sesión es de Administrador e Identity lo confirma, así que nunca se llega al catálogo de carteras ni al
        // equipo del Coordinador CAE, que van a null a propósito por el mismo motivo que userManager.
        var consulta = new ObtenerDelegacionesQueryHandler(
            contexto, _sesion, contexto, new IdentityQueConfirmaAlAdministrador(), null!, null!);

        using (AmbitoTenantExplicito.Establecer(tenantActivo))
        {
            var usuarios = await directorio.ObtenerRolesDeOperadoresDelegadosAsync();

            var lista = await consulta.Handle(
                new ObtenerDelegacionesQuery(tenantOrigen == tenantActivo ? null : tenantActivo), CancellationToken.None);
            var personas = lista
                .Where(d => d.Activa && d.TenantClienteId == tenantActivo)
                .SelectMany(d => d.Operadores.Select(o => (d.EsSoporte, d.OperacionDelTenantEntero, o.UsuarioId, o.Rol)))
                .ToList();
            var usuarioIds = personas.Select(p => p.UsuarioId).Distinct().ToList();
            var rolesDeOrigen = (await (
                    from usuarioRol in contexto.UserRoles
                    where usuarioIds.Contains(usuarioRol.UserId)
                    join rol in contexto.Roles on usuarioRol.RoleId equals rol.Id
                    select new { usuarioRol.UserId, rol.Name })
                    .ToListAsync())
                .GroupBy(r => r.UserId)
                .ToDictionary(g => g.Key, g => g.Select(r => r.Name!).Order(StringComparer.Ordinal).First());

            var delegaciones = personas
                .GroupBy(p => p.UsuarioId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(p => TenantsBeneficiariosAutorizados.RolEjercidoEnTenantBeneficiario(
                            p.EsSoporte, p.OperacionDelTenantEntero, p.Rol, rolesDeOrigen.GetValueOrDefault(p.UsuarioId)))
                        .Distinct()
                        .Single());

            return (usuarios, delegaciones);
        }
    }

    private static ApplicationUser CrearUsuario(Guid id, Guid tenantId, string alias) => new()
    {
        Id = id,
        TenantId = tenantId,
        UserName = $"{alias}@caemanager.local",
        NormalizedUserName = $"{alias}@CAEMANAGER.LOCAL".ToUpperInvariant(),
        Email = $"{alias}@caemanager.local",
        NormalizedEmail = $"{alias}@CAEMANAGER.LOCAL".ToUpperInvariant(),
        NombreCompleto = alias,
        EmailConfirmed = true,
        SecurityStamp = Guid.NewGuid().ToString(),
        ConcurrencyStamp = Guid.NewGuid().ToString()
    };

    private sealed class TenantActualPorAmbito : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual;
    }

    /// <summary>La persona de la sesión, cambiable entre pasos: el interceptor la lee en cada apertura de conexión.</summary>
    private sealed class UsuarioConmutable : ICurrentUserService
    {
        public Guid? UsuarioId { get; set; }
        public string? Rol { get; set; }
        public Guid? TenantOrigenId { get; set; }

        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult(UsuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult(Rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult(Rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult(TenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    /// <summary>
    /// Identity para la puerta de lectura de <see cref="ObtenerDelegacionesQueryHandler"/>: confirma solo el rol
    /// Administrador, que es el de todas las sesiones de este test. Lo demás no lo usa la consulta y estalla si un día lo hiciera.
    /// </summary>
    private sealed class IdentityQueConfirmaAlAdministrador : IDirectorioUsuariosService
    {
        public Task<bool> EsCuentaActivaConRolAsync(Guid usuarioId, Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            Task.FromResult(rol == "Administrador");

        public Task<bool> EsVisibleEnTenantActualAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Guid?> ObtenerTenantDeUsuarioAsync(Guid usuarioId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Guid>> ObtenerCuentasActivasConRolAsync(
            Guid tenantId, string rol, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
