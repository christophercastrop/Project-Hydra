using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// D-7 (2026-10-02): el reparto de la Asignación de Cartera por Cliente empresarial está retirado, y la
/// migración <c>ConvierteCarterasPorClienteATenantEntero</c> convierte una sola vez los datos que ya
/// existen en staging y producción: la cartera de un Gestor CAE es siempre el Tenant entero.
///
/// <para>
/// Lo que se prueba es el contrato de la conversión sobre una base que <b>ya tiene</b> carteras por
/// Cliente empresarial —el estado previo se construye sobre el esquema anterior a la contracción con
/// <see cref="CarteraLegadaPorCliente"/>, porque el dominio ya no admite una cartera por Cliente empresarial—: quién gana la universal, quién no, qué se cierra y con qué
/// motivo, que la conversión nunca alarga una caducidad ni concede un rol de Propiedad ni convierte
/// bajo una operación acotada, que no toca lo que no es por Cliente empresarial, y que es idempotente.
/// El resultado sobre el servicio de alcance se comprueba en <c>AlcanceDespuesDeConvertirLasCarterasTests</c>.
/// </para>
/// </summary>
public class ConvierteCarterasPorClienteATenantEnteroTests(CarterasConvertidas conversion)
    : IClassFixture<CarterasConvertidas>
{
    // ── El estado previo, para que ninguna aserción de abajo sea verde por vacío ──

    [Fact]
    public async Task Control_positivo_la_base_previa_tiene_carteras_por_Cliente_empresarial_vigentes()
    {
        await using var datos = new EscenarioDeCarteras();
        await datos.SembrarAsync();

        await using var contexto = datos.NuevoContexto(null);

        (await contexto.AsignacionesCartera.CountAsync(c => c.AmbitoRelacionClienteId != null && c.Estado == EstadoAsignacion.Vigente))
            .Should().BeGreaterThan(8);
        (await contexto.AsignacionesCartera.CountAsync(c => c.UsuarioId == datos.DosClientes && c.AmbitoRelacionClienteId != null))
            .Should().Be(2);
    }

    [Fact]
    public async Task El_instrumento_ve_todos_los_Tenants_porque_la_tabla_no_tiene_RLS_forzada()
    {
        await using var datos = new EscenarioDeCarteras();
        await datos.SembrarAsync();

        // La migración la ejecuta el propietario de la tabla. Si AsignacionesCartera tuviera FORCE ROW LEVEL
        // SECURITY, ese propietario pasaría por las políticas y el SELECT/UPDATE de la conversión vería 0
        // filas sin ruido (la trampa de F1 del plan de migración). Este control fija el supuesto.
        await using var contexto = datos.NuevoContexto(null);
        var conexion = contexto.Database.GetDbConnection();
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = "SELECT relrowsecurity, relforcerowsecurity FROM pg_class WHERE relname = 'AsignacionesCartera'";
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("la RLS está activada");
        lector.GetBoolean(1).Should().BeFalse("pero no forzada: el propietario no pasa por la política");
    }

    // ── La conversión ──────────────────────────────────────────────────────

    [Fact]
    public Task Quien_tenia_carteras_por_Cliente_empresarial_pasa_a_tener_una_sola_universal_y_las_otras_se_cierran() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.DosClientes).ToListAsync();

            var universales = del.Where(c => c.Ambito.EsUniversal).ToList();
            universales.Should().ContainSingle();
            universales[0].Estado.Should().Be(EstadoAsignacion.Vigente);
            universales[0].Rol.Should().BeNull("una cartera interna no lleva rol propio");
            universales[0].VigenciaHasta.Should().BeNull();
            universales[0].PropietarioTenantId.Should().Be(datos.InternoId);
            universales[0].OperadorTenantId.Should().Be(datos.InternoId);

            var porCliente = del.Where(c => c.AmbitoRelacionClienteId != null).ToList();
            porCliente.Should().HaveCount(2, "el histórico se conserva: se cierra, no se borra");
            porCliente.Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada && c.MotivoCierre == MotivoCierreAsignacion.Reorganizada);
        });

    [Fact]
    public Task Si_ya_tenia_una_universal_vigente_no_se_abre_otra_y_se_cierra_la_de_Cliente_empresarial() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.YaTieneUniversal).ToListAsync();

            del.Count(c => c.Ambito.EsUniversal && c.Estado == EstadoAsignacion.Vigente).Should().Be(1);
            del.Should().Contain(c => c.AmbitoRelacionClienteId != null && c.Estado == EstadoAsignacion.Cerrada);
        });

    [Fact]
    public Task La_conversion_nunca_alarga_una_caducidad() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {

            var conCaducidad = await contexto.AsignacionesCartera
                .SingleAsync(c => c.UsuarioId == datos.ConCaducidad && c.AmbitoRelacionClienteId == null && c.Estado == EstadoAsignacion.Vigente);
            conCaducidad.VigenciaHasta.Should().BeCloseTo(datos.CaducidadFutura, TimeSpan.FromSeconds(1));

            var indefinida = await contexto.AsignacionesCartera
                .SingleAsync(c => c.UsuarioId == datos.IndefinidaYConCaducidad && c.AmbitoRelacionClienteId == null && c.Estado == EstadoAsignacion.Vigente);
            indefinida.VigenciaHasta.Should().BeNull("si alguna del grupo era indefinida, la universal también");
        });

    [Fact]
    public Task Una_cartera_caducada_programada_o_solo_historica_no_se_convierte() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            foreach (var usuario in new[] { datos.CaducadaSinCerrar, datos.Programada, datos.SoloHistorico })
            {
                var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == usuario).ToListAsync();
                del.Should().NotBeEmpty("control: el usuario sí tenía carteras");
                del.Should().NotContain(c => c.Ambito.EsUniversal, "lo que no concedía alcance hoy no pasa a concederlo");
                del.Should().OnlyContain(c => c.Estado == EstadoAsignacion.Cerrada);
            }
        });

    [Fact]
    public Task Bajo_un_Operador_CAE_externo_la_universal_conserva_el_rol_y_cuelga_de_la_misma_operacion() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {

            foreach (var (usuario, rol) in new[] { (datos.GestorExterno, Roles.GestorCae), (datos.CoordinadorExterno, Roles.CoordinadorCae) })
            {
                var anterior = await contexto.AsignacionesCartera.SingleAsync(c => c.UsuarioId == usuario && c.AmbitoRelacionClienteId != null);
                var universal = await contexto.AsignacionesCartera.SingleAsync(c => c.UsuarioId == usuario && c.AmbitoRelacionClienteId == null && c.AmbitoCentroId == null && c.AmbitoTrabajadorId == null && c.AmbitoProyectoId == null);

                universal.Rol.Should().Be(rol);
                universal.Estado.Should().Be(EstadoAsignacion.Vigente);
                universal.AsignacionOperacionId.Should().Be(anterior.AsignacionOperacionId);
                universal.PropietarioTenantId.Should().Be(datos.PropietarioId);
                universal.OperadorTenantId.Should().Be(datos.OperadorId);
                anterior.Estado.Should().Be(EstadoAsignacion.Cerrada);
            }
        });

    [Fact]
    public Task Un_rol_de_Propiedad_no_se_convierte_nunca_y_su_cartera_se_cierra() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.PropiedadExterna).ToListAsync();

            del.Should().ContainSingle("solo la fila original");
            del[0].Estado.Should().Be(EstadoAsignacion.Cerrada);
            del[0].MotivoCierre.Should().Be(MotivoCierreAsignacion.Reorganizada);
            (await contexto.AsignacionesCartera.AnyAsync(c => c.Rol == Roles.Administrador && c.AmbitoRelacionClienteId == null && c.Estado == EstadoAsignacion.Vigente))
                .Should().BeFalse("una cartera no concede Administrador (decisión del 2026-09-23)");
        });

    [Fact]
    public Task Bajo_una_operacion_acotada_al_mismo_Cliente_la_universal_da_lo_mismo_y_no_se_pierde_nada() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            // El ámbito efectivo era {X} (cartera por X ∩ operación acotada a X). Una universal bajo esa operación
            // da exactamente {X}: convertirla no gana ni pierde alcance.
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.BajoOperacionAcotada).ToListAsync();

            del.Should().HaveCount(2);
            del.Single(c => c.AmbitoRelacionClienteId != null).Estado.Should().Be(EstadoAsignacion.Cerrada);
            var universal = del.Single(c => c.Ambito.EsUniversal);
            universal.Estado.Should().Be(EstadoAsignacion.Vigente);
            universal.AsignacionOperacionId.Should().Be(del.Single(c => c.AmbitoRelacionClienteId != null).AsignacionOperacionId,
                "cuelga de la misma operación acotada: la intersección sigue dando solo ese Cliente");
        });

    [Fact]
    public Task Bajo_una_operacion_acotada_a_otro_Cliente_el_ambito_efectivo_era_vacio_y_se_cierra_sin_convertir() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            // Cartera por Y bajo una operación acotada a X: la intersección era vacía, no daba nada. Una universal
            // bajo esa operación daría X: convertirla concedería lo que no concedía.
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.BajoOperacionAcotadaAOtroCliente).ToListAsync();

            del.Should().ContainSingle();
            del[0].Estado.Should().Be(EstadoAsignacion.Cerrada);
        });

    [Fact]
    public Task Una_cartera_interna_de_un_usuario_que_en_Identity_es_Administrador_no_se_convierte() =>
        conversion.ComprobarAsync(async (datos, contexto) =>
        {
            // Las carteras internas no llevan rol propio: el de Identity decide. Una universal latente sobre una
            // cuenta de Propiedad se activaría si algún día cambiara de rol.
            var del = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == datos.AdministradorInterno).ToListAsync();

            del.Should().ContainSingle();
            del[0].Estado.Should().Be(EstadoAsignacion.Cerrada);
            del[0].MotivoCierre.Should().Be(MotivoCierreAsignacion.Reorganizada);
        });

    [Fact]
    public async Task No_cambia_nada_para_quien_no_tenia_cartera_por_Cliente_empresarial_ni_en_otros_Tenants()
    {
        await using var datos = new EscenarioDeCarteras();
        await datos.SembrarAsync();

        var antes = await datos.InstantaneaAsync(datos.GestorAjeno);

        await datos.MigrarAsync();

        (await datos.InstantaneaAsync(datos.GestorAjeno)).Should().BeEquivalentTo(antes, "la fila de otro Tenant ni se toca ni cambia de versión");

        await using var verificacion = datos.NuevoContexto(null);
        (await verificacion.AsignacionesCartera.CountAsync(c => c.PropietarioTenantId == datos.AjenoId)).Should().Be(1);
    }

    [Fact]
    public Task Tras_convertir_ninguna_cartera_por_Cliente_empresarial_queda_viva() =>
        conversion.ComprobarAsync(async (_, contexto) =>
        {
            (await contexto.AsignacionesCartera.CountAsync(c => c.AmbitoRelacionClienteId != null && c.Estado != EstadoAsignacion.Cerrada))
                .Should().Be(0);
        });

    [Fact]
    public async Task La_conversion_es_idempotente()
    {
        await using var datos = new EscenarioDeCarteras();
        await datos.SembrarAsync();

        await datos.MigrarAsync();
        var primera = await datos.TodasAsync();

        // Down no hace nada: deshacer y volver a aplicar ejecuta otra vez el SQL sobre los datos ya convertidos.
        await using (var contexto = datos.ContextoParaMigrar())
        {
            var migrador = contexto.GetService<IMigrator>();
            await migrador.MigrateAsync(datos.MigracionAnterior);
            await migrador.MigrateAsync();
        }

        var segunda = await datos.TodasAsync();
        segunda.Should().BeEquivalentTo(primera, "una segunda ejecución no encuentra nada que convertir");
    }

    [Fact]
    public async Task Down_no_repone_el_reparto_por_Cliente_empresarial()
    {
        await using var datos = new EscenarioDeCarteras();
        await datos.SembrarAsync();

        await datos.MigrarAsync();
        await using (var contexto = datos.ContextoParaMigrar())
            await contexto.GetService<IMigrator>().MigrateAsync(datos.MigracionAnterior);

        await using var verificacion = datos.NuevoContexto(null);
        (await verificacion.AsignacionesCartera.CountAsync(c => c.AmbitoRelacionClienteId != null && c.Estado != EstadoAsignacion.Cerrada))
            .Should().Be(0, "el modo retirado no se repone: las universales abiertas y las cerradas quedan como están");
    }
}

/// <summary>Una conversión real para los casos que solo consultan su resultado.</summary>
public sealed class CarterasConvertidas : IAsyncLifetime
{
    private EscenarioDeCarteras? _datos;

    public Task InitializeAsync() => Task.CompletedTask;

    internal async Task ComprobarAsync(Func<DatosDeConversion, CaeManagerDbContext, Task> comprobar)
    {
        // Los casos de la clase son secuenciales. Los controles del estado previo, Down y la repetición
        // usan bases propias y pueden ejecutarse por separado sin depender del éxito de esta conversión.
        if (_datos is null)
        {
            var datos = new EscenarioDeCarteras();
            try
            {
                await datos.SembrarAsync();
                await datos.MigrarAsync();
                _datos = datos;
            }
            catch
            {
                await datos.DisposeAsync();
                throw;
            }
        }

        await using var contexto = _datos.NuevoContexto(null);
        await using var lectura = await contexto.Database.BeginTransactionAsync();
        await contexto.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
        await comprobar(_datos, contexto);
    }

    public async Task DisposeAsync()
    {
        if (_datos is not null)
            await _datos.DisposeAsync();
    }
}

/// <summary>Las lecturas reciben los valores de referencia sin acceso a los métodos de siembra ni de migración.</summary>
internal abstract class DatosDeConversion
{
    protected readonly Tenant _interno = new("Tenant interno de la conversión");
    protected readonly Tenant _propietario = new("Tenant propietario de la conversión");
    protected readonly Tenant _operador = new("Operador CAE externo de la conversión");
    protected readonly Tenant _ajeno = new("Tenant ajeno de la conversión");

    internal Guid InternoId => _interno.Id;
    internal Guid PropietarioId => _propietario.Id;
    internal Guid OperadorId => _operador.Id;
    internal Guid AjenoId => _ajeno.Id;

    // Tenant interno (operación raíz).
    internal Guid DosClientes { get; } = Guid.NewGuid();
    internal Guid YaTieneUniversal { get; } = Guid.NewGuid();
    internal Guid ConCaducidad { get; } = Guid.NewGuid();
    internal Guid IndefinidaYConCaducidad { get; } = Guid.NewGuid();
    internal Guid CaducadaSinCerrar { get; } = Guid.NewGuid();
    internal Guid SoloHistorico { get; } = Guid.NewGuid();
    internal Guid Programada { get; } = Guid.NewGuid();

    // Tenant propietario con Operador CAE externo.
    internal Guid GestorExterno { get; } = Guid.NewGuid();
    internal Guid CoordinadorExterno { get; } = Guid.NewGuid();
    internal Guid PropiedadExterna { get; } = Guid.NewGuid();
    internal Guid BajoOperacionAcotada { get; } = Guid.NewGuid();
    internal Guid BajoOperacionAcotadaAOtroCliente { get; } = Guid.NewGuid();
    internal Guid AdministradorInterno { get; } = Guid.NewGuid();

    // Tenant ajeno: ya tiene su universal y ninguna por Cliente empresarial.
    internal Guid GestorAjeno { get; } = Guid.NewGuid();

    internal DateTime CaducidadFutura { get; private protected set; }
}

internal sealed class EscenarioDeCarteras : DatosDeConversion, IAsyncDisposable
{
    private const string MigracionDelCambio = "20261002185604_ConvierteCarterasPorClienteATenantEntero";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeClonAnteriorA(MigracionDelCambio);

    /// <summary>La migración inmediatamente anterior a la del cambio: así la constante no caduca cuando entre otra posterior.</summary>
    internal string MigracionAnterior
    {
        get
        {
            using var contexto = ContextoParaMigrar();
            var migraciones = contexto.Database.GetMigrations().ToList();
            var indice = migraciones.IndexOf(MigracionDelCambio);
            indice.Should().BeGreaterThan(0, "la migración del cambio existe en el ensamblado y no es la línea base");
            return migraciones[indice - 1];
        }
    }

    internal async Task SembrarAsync()
    {
        // La base llega deshecha hasta la migración anterior a la del cambio, como estaba en staging y
        // producción antes de desplegarlo.
        await using (var contexto = NuevoContexto(null))
        {
            contexto.Tenants.AddRange(_interno, _propietario, _operador, _ajeno);
            await contexto.SaveChangesAsync();
        }

        var ahora = DateTime.UtcNow;
        CaducidadFutura = ahora.AddDays(10);

        await SembrarInternoAsync(ahora);
        await SembrarExternoAsync(ahora);
        await SembrarAjenoAsync(ahora);
    }

    public async ValueTask DisposeAsync() => await BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    // ── Estado previo ──────────────────────────────────────────────────────

    private async Task SembrarInternoAsync(DateTime ahora)
    {
        await using var contexto = NuevoContexto(_interno.Id);
        var raiz = AsignacionOperacion.Raiz(_interno.Id, ServicioCae.Outbound, ahora.AddDays(-60), ahora.AddDays(-60));
        contexto.AsignacionesOperacion.Add(raiz);

        // IX_AsignacionesCartera_ResponsableRelacionVigente: un solo responsable vigente por Cliente
        // empresarial, así que cada cartera por Cliente empresarial lleva el suyo.
        var clientes = Enumerable.Range(0, 11).Select(i => Cliente(contexto, $"Cliente interno {i}")).ToList();
        await contexto.SaveChangesAsync();

        AsignacionCartera Interna(Guid usuario, int cliente, DateTime desde, DateTime? hasta = null) =>
            CarteraLegadaPorCliente.Interna(raiz, usuario, clientes[cliente].Id, desde, hasta, ahora);

        contexto.AsignacionesCartera.AddRange(
            Interna(DosClientes, 0, ahora.AddDays(-30)),
            Interna(DosClientes, 1, ahora.AddDays(-20)),
            Interna(YaTieneUniversal, 2, ahora.AddDays(-30)),
            AsignacionCartera.Interna(raiz, YaTieneUniversal, AmbitoAsignacion.Universal, ahora.AddDays(-5), null, ahora),
            Interna(ConCaducidad, 3, ahora.AddDays(-30), CaducidadFutura),
            Interna(IndefinidaYConCaducidad, 4, ahora.AddDays(-30), ahora.AddDays(5)),
            Interna(IndefinidaYConCaducidad, 5, ahora.AddDays(-30)),
            Interna(CaducadaSinCerrar, 6, ahora.AddDays(-30), ahora.AddDays(-1)),
            Interna(Programada, 7, ahora.AddDays(5), ahora.AddDays(50)));

        // Una cuenta del propio Tenant que en Identity es Administrador, con una cartera interna (sin rol propio).
        var rolAdministrador = await contexto.Roles.SingleAsync(x => x.Name == Roles.Administrador);
        await SiembraDeCuentasEnEsquemaAnterior.InsertarAsync(contexto, new ApplicationUser
        {
            Id = AdministradorInterno,
            TenantId = _interno.Id,
            UserName = "admin@conversion.test",
            Email = "admin@conversion.test",
        });
        contexto.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = AdministradorInterno, RoleId = rolAdministrador.Id });
        contexto.AsignacionesCartera.Add(Interna(AdministradorInterno, 9, ahora.AddDays(-30)));

        var historica = Interna(SoloHistorico, 8, ahora.AddDays(-40));
        historica.Cerrar(MotivoCierreAsignacion.Revocada, ahora.AddDays(-10));
        contexto.AsignacionesCartera.Add(historica);

        await contexto.SaveChangesAsync();
    }

    private async Task SembrarExternoAsync(DateTime ahora)
    {
        await using var contexto = NuevoContexto(_propietario.Id);
        var externa = AsignacionOperacion.Externa(
            _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal, ahora.AddDays(-60), null, ahora.AddDays(-60));
        contexto.AsignacionesOperacion.Add(externa);

        var clientes = Enumerable.Range(0, 5).Select(i => Cliente(contexto, $"Cliente externo {i}")).ToList();
        await contexto.SaveChangesAsync();

        var acotada = AsignacionOperacion.Externa(
            _propietario.Id, _operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clientes[3].Id),
            ahora.AddDays(-60), null, ahora.AddDays(-60));
        contexto.AsignacionesOperacion.Add(acotada);
        await contexto.SaveChangesAsync();

        AsignacionCartera Externa(AsignacionOperacion operacion, Guid usuario, string rol, int cliente) =>
            CarteraLegadaPorCliente.Externa(operacion, usuario, rol, clientes[cliente].Id, ahora.AddDays(-30), null, ahora);

        contexto.AsignacionesCartera.AddRange(
            Externa(externa, GestorExterno, Roles.GestorCae, 0),
            Externa(externa, CoordinadorExterno, Roles.CoordinadorCae, 1),
            Externa(externa, PropiedadExterna, Roles.Administrador, 2),
            Externa(acotada, BajoOperacionAcotada, Roles.GestorCae, 3),
            Externa(acotada, BajoOperacionAcotadaAOtroCliente, Roles.GestorCae, 4));

        await contexto.SaveChangesAsync();
    }

    private async Task SembrarAjenoAsync(DateTime ahora)
    {
        await using var contexto = NuevoContexto(_ajeno.Id);
        var raiz = AsignacionOperacion.Raiz(_ajeno.Id, ServicioCae.Outbound, ahora.AddDays(-60), ahora.AddDays(-60));
        contexto.AsignacionesOperacion.Add(raiz);
        await contexto.SaveChangesAsync();

        contexto.AsignacionesCartera.Add(
            AsignacionCartera.Interna(raiz, GestorAjeno, AmbitoAsignacion.Universal, ahora.AddDays(-5), null, ahora));
        await contexto.SaveChangesAsync();
    }

    private static int _secuenciaCif;

    private static Empresa Cliente(CaeManagerDbContext contexto, string razonSocial)
    {
        var cliente = Empresa.CrearComoCliente(razonSocial, DatosPruebaSeeder.GenerarCifValido(8_000_000 + Interlocked.Increment(ref _secuenciaCif)), false, null, null);
        contexto.Empresas.Add(cliente);
        return cliente;
    }

    // ── Arnés ──────────────────────────────────────────────────────────────

    internal async Task MigrarAsync()
    {
        await using var contexto = ContextoParaMigrar();
        await contexto.GetService<IMigrator>().MigrateAsync();
    }

    internal async Task<List<(Guid Id, string Estado, string? Motivo, Guid Version, DateTime? Hasta)>> InstantaneaAsync(Guid usuario)
    {
        await using var contexto = NuevoContexto(null);
        var filas = await contexto.AsignacionesCartera.Where(c => c.UsuarioId == usuario).ToListAsync();
        return filas.Select(c => (c.Id, c.Estado.ToString(), c.MotivoCierre?.ToString(), c.Version, c.VigenciaHasta)).ToList();
    }

    internal async Task<List<(Guid Usuario, string Estado, bool Universal, string? Motivo)>> TodasAsync()
    {
        await using var contexto = NuevoContexto(null);
        var filas = await contexto.AsignacionesCartera.ToListAsync();
        return filas
            .Select(c => (c.UsuarioId, c.Estado.ToString(), c.Ambito.EsUniversal, c.MotivoCierre?.ToString()))
            .OrderBy(x => x.UsuarioId).ThenBy(x => x.Item2).ThenBy(x => x.Item3).ThenBy(x => x.Item4)
            .ToList();
    }

    internal CaeManagerDbContext NuevoContexto(Guid? tenantId)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = ModeloSinColumnasDeConectores.Opciones()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;
        // Esta clase retrocede a un esquema anterior a la columna EsPrincipal: ver ContextoAnteriorALaMarcaDePrincipal.
        return new ContextoAnteriorALaMarcaDePrincipal(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    /// <summary>El contexto real: EF solo descubre las migraciones con el tipo exacto del contexto.</summary>
    internal CaeManagerDbContext ContextoParaMigrar()
    {
        var opciones = ModeloSinColumnasDeConectores.Opciones()
            .UseNpgsql(_cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .Options;
        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = null });
    }
}
