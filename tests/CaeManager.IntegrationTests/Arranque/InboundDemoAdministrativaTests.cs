using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

/// <summary>
/// Una base nueva con la composición real (la del arnés del piloto Outbound: tráfico como cae_app_runtime, almacén en disco
/// y un espía de <see cref="IEmailService"/> registrado el último) sobre la que se siembra la demo Inbound por la vía
/// administrativa en <c>Production</c>, una vez en la inicialización y otra en el test de la repetición.
/// </summary>
public sealed class InboundDemoAdministrativaFixture : IAsyncLifetime
{
    public const string Dominio = "demo-ejemplo.es";

    internal ArnesPilotoOutbound Arnes { get; private set; } = null!;
    internal InboundDemoAdministrativa.Resultado Primera { get; private set; } = null!;
    internal LoggerDeCaptura LogPrimera { get; } = new();
    internal string SalidaPrimera { get; private set; } = string.Empty;
    internal string ContenidoFicheroPrimera { get; private set; } = string.Empty;
    internal string Directorio { get; } = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;

    internal static InboundDemoAdministrativa.Opciones Opciones(string directorio) =>
        new(Dominio, directorio, "Production", ArnesPilotoOutbound.FechaDemostracion());

    public async Task InitializeAsync()
    {
        Arnes = await ArnesPilotoOutbound.CrearAsync();
        Primera = await SembrarAsync(Opciones(Directorio), LogPrimera);
        ContenidoFicheroPrimera = await File.ReadAllTextAsync(Primera.FicheroCredenciales);

        using var salida = new StringWriter();
        using var errores = new StringWriter();
        InboundDemoAdministrativa.Informar(Primera, "Production", salida, errores);
        SalidaPrimera = salida + errores.ToString();
    }

    internal Task<InboundDemoAdministrativa.Resultado> SembrarAsync(InboundDemoAdministrativa.Opciones opciones, ILogger logger) =>
        SembrarEnAsync(Arnes, opciones, logger);

    /// <summary>La siembra administrativa en Production sobre la base de <paramref name="arnes"/>, juzgando la fecha con <paramref name="hoy"/>.</summary>
    internal static async Task<InboundDemoAdministrativa.Resultado> SembrarEnAsync(
        ArnesPilotoOutbound arnes, InboundDemoAdministrativa.Opciones opciones, ILogger logger, DateOnly? hoy = null,
        bool seguroAntiguo = false)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;

        var db = sp.GetRequiredService<CaeManagerDbContext>();
        if (seguroAntiguo)
            SimularAltaAntigua(db);
        return await InboundDemoAdministrativa.EjecutarAsync(
            db,
            () => sp.GetRequiredService<FabricaContextoDeBootstrap>().Crear(),
            sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<IUserStore<ApplicationUser>>(),
            sp.GetRequiredService<IFileStorageService>(), new ConfigurationBuilder().Build(), new EntornoDePrueba("Production"),
            opciones, hoy ?? DiaDeNegocio.Hoy(), logger, CancellationToken.None);
    }

    // Antes de la auditoría del alta, como en la siembra antigua. Una edición posterior no sería el mismo caso.
    internal static void SimularAltaAntigua(CaeManagerDbContext db) =>
        db.SavingChanges += (_, _) =>
        {
            foreach (var entrada in db.ChangeTracker.Entries<RequisitoPlantilla>()
                         .Where(e => e.State == EntityState.Added && e.Entity.Criterio == "Cobertura mínima de 600.000 € por siniestro."))
                entrada.Property(r => r.AmbitoDocumento).CurrentValue = AmbitoDocumentoRequisito.EspecificoTce;
        };

    public async Task DisposeAsync()
    {
        await Arnes.DisposeAsync();
        if (Directory.Exists(Directorio))
            Directory.Delete(Directorio, recursive: true);
    }
}

/// <summary>
/// <b>La vía administrativa de la demo Inbound siembra en Production el lote de Development sin la contraseña compartida y
/// sin enviar un correo.</b> Lo que aquí se mide es lo que la separa de la siembra local: contraseñas únicas, solo en el
/// fichero y ausentes del registro y de la salida; cuentas de un dominio propio; ningún tipo de documento de salud salvo el certificado de aptitud (D7);
/// ningún intento de correo; la autoverificación sin discrepancias, y una repetición que no escribe ni reentrega
/// contraseñas. Las negativas que no tocan la base están en <c>InboundDemoAdministrativaPrecondicionesTests</c>; las que la
/// leen, y el control negativo de la autoverificación, en <see cref="InboundDemoAdministrativaNegativasTests"/>.
/// </summary>
public class InboundDemoAdministrativaTests(InboundDemoAdministrativaFixture fixture) : IClassFixture<InboundDemoAdministrativaFixture>
{
    private ArnesPilotoOutbound Arnes => fixture.Arnes;

    [Fact]
    public void Siembra_el_lote_entero_y_la_autoverificacion_no_encuentra_discrepancias()
    {
        fixture.Primera.Escribio.Should().BeTrue();
        fixture.Primera.Tenants.Select(t => t.Nombre).Should().BeEquivalentTo(InboundDemoSeeder.NombresTenants);
        fixture.Primera.Discrepancias.Should().BeEmpty();
        fixture.Primera.Medido.Should().Contain(m => m.Contains("seguro general sí"));
        fixture.SalidaPrimera.Should().Contain("Autoverificación: el lote es el que la siembra declara");
    }

    /// <summary>
    /// D3 en staging: la vía administrativa marca como participantes TEC los tres Tenants TEC del lote, con la identidad de
    /// bootstrap del servicio migrador, y ningún otro Tenant; el Tenant TCE no.
    /// </summary>
    [Fact]
    public async Task Marca_como_participantes_TEC_solo_los_tres_Tenants_TEC_del_lote()
    {
        using var ambito = Arnes.Servicios.CreateScope();
        await using var bootstrap = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
        var marcados = await bootstrap.Tenants.IgnoreQueryFilters().Where(t => t.EsParticipanteTec).Select(t => t.Nombre).ToListAsync();

        marcados.Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
        marcados.Should().NotContain(InboundDemoSeeder.NombreTenantTce);
    }

    [Fact]
    public void No_intenta_enviar_ningun_correo()
    {
        Arnes.Correo.Intentos.Should().BeEmpty(
            "en staging el SMTP es real y no tiene guarda: ni el alta de los Tenants ni el de las cuentas ni la línea Inbound escriben a nadie");
    }

    [Fact]
    public async Task Las_cuentas_son_del_dominio_propio_con_una_contrasena_distinta_que_solo_esta_en_el_fichero()
    {
        using var json = JsonDocument.Parse(fixture.ContenidoFicheroPrimera);
        var cuentas = json.RootElement.GetProperty("cuentas").EnumerateArray()
            .Select(c => (Email: c.GetProperty("email").GetString()!, Contrasena: c.GetProperty("contrasena").GetString()!))
            .ToList();

        cuentas.Should().HaveCount(5).And.OnlyContain(c => c.Email.EndsWith("@" + InboundDemoAdministrativaFixture.Dominio));
        cuentas.Select(c => c.Contrasena).Should().OnlyHaveUniqueItems().And.NotContain(c => string.IsNullOrEmpty(c));
        fixture.Primera.Cuentas.Should().OnlyContain(c => c.ContrasenaEntregada);

        var registro = string.Join("\n", fixture.LogPrimera.Mensajes);
        registro.Should().NotBeNullOrWhiteSpace("control positivo: el registro captura los mensajes de la siembra");
        foreach (var (email, contrasena) in cuentas)
        {
            registro.Should().NotContain(contrasena);
            fixture.SalidaPrimera.Should().NotContain(contrasena).And.Contain(email);
        }

        using var ambito = Arnes.Servicios.CreateScope();
        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        using var identificacion = AmbitoIdentificacionSinTenant.Abrir();
        foreach (var (email, contrasena) in cuentas)
        {
            var usuario = await userManager.FindByEmailAsync(email);
            usuario.Should().NotBeNull();
            usuario!.EmailConfirmed.Should().BeTrue("la cuenta nace confirmada: no hace falta un correo de confirmación");
            (await userManager.CheckPasswordAsync(usuario, contrasena)).Should().BeTrue($"la contraseña del fichero es la de {email}");
        }
    }

    [Fact]
    public async Task Ningun_Tenant_del_lote_tiene_mas_tipo_de_salud_que_el_certificado_de_aptitud()
    {
        var conSalud = await Arnes.ComoBootstrapAsync(async b =>
        {
            var nombres = InboundDemoSeeder.NombresTenants.ToList();
            var ids = await b.Tenants.Where(t => nombres.Contains(t.Nombre)).Select(t => t.Id).ToListAsync();
            ids.Should().HaveCount(4, "control positivo: el instrumento ve los Tenants del lote");
            (await b.TiposDocumento.IgnoreQueryFilters().CountAsync(t => ids.Contains(t.TenantId))).Should().BePositive(
                "control positivo: el instrumento ve el catálogo de esos Tenants, así que un cero de salud es una ausencia");
            return await b.TiposDocumento.IgnoreQueryFilters()
                .Where(t => ids.Contains(t.TenantId) && t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud)
                .Select(t => new { t.TenantId, t.Nombre, t.SoloConclusionAptitud }).ToListAsync();
        });

        conSalud.Select(t => t.TenantId).Should().OnlyHaveUniqueItems().And.HaveCount(4, "uno por Tenant");
        conSalud.Should().OnlyContain(t => t.Nombre == "Certificado de aptitud médica" && t.SoloConclusionAptitud,
            "D7: los demás tipos de salud solo existen en Development");
    }

    [Fact]
    public async Task Repetir_la_orden_no_escribe_ni_vuelve_a_entregar_contrasenas()
    {
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var segunda = await fixture.SembrarAsync(InboundDemoAdministrativaFixture.Opciones(directorio), new LoggerDeCaptura());

            segunda.Escribio.Should().BeFalse();
            segunda.Discrepancias.Should().BeEmpty();
            segunda.Cuentas.Should().HaveCount(5).And.OnlyContain(c => !c.ContrasenaEntregada);

            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(segunda.FicheroCredenciales));
            json.RootElement.GetProperty("cuentas").EnumerateArray()
                .Should().OnlyContain(c => c.GetProperty("contrasena").ValueKind == JsonValueKind.Null);
            Arnes.Correo.Intentos.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>La fecha solo se exige si queda algo por sembrar: con el lote entero, una fecha ya pasada no lo niega.</summary>
    [Fact]
    public async Task Con_el_lote_entero_una_fecha_pasada_no_se_niega_y_no_escribe()
    {
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var hoy = DiaDeNegocio.Hoy();
            InboundDemoAdministrativa.MotivoFechaNoUtilizable(hoy.AddDays(-1), hoy).Should().NotBeNull(
                "control: con algo pendiente, esta fecha se negaría");

            var repeticion = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                Arnes, InboundDemoAdministrativaFixture.Opciones(directorio) with { FechaDemostracion = hoy.AddDays(-1) },
                new LoggerDeCaptura(), hoy);

            repeticion.Escribio.Should().BeFalse();
            repeticion.Discrepancias.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }
}

/// <summary>
/// <b>Las negativas de la vía administrativa que leen la base se niegan antes de escribir nada</b>, cada una en una base
/// nueva: un nombre del lote ocupado por un Tenant sin marcador de demo, un Tenant del lote con datos de otra versión, una
/// fecha de demostración pasada con algo pendiente y una cuenta del lote que pertenece a otro Tenant. En cada caso se mide,
/// con la identidad de bootstrap y sin filtros, que la base queda igual, que no se crea el fichero de credenciales ni un
/// fichero en el almacén y que no se intenta ningún correo.
/// <para>
/// Código de salida: la negativa es una <see cref="InvalidOperationException"/> que sale de <c>EjecutarAsync</c>; el único
/// <c>catch (Exception)</c> del modo en <c>Program.cs</c> la convierte en <c>Environment.ExitCode = 1</c> con
/// <see cref="InboundDemoAdministrativa.MensajeDeInterrupcion"/>, y eso lo fija el test de arquitectura
/// <c>InboundDemoSoloDesdeElModoCliTests.Cualquier_excepcion_del_modo_termina_con_codigo_distinto_de_cero_y_diciendo_como_reanudar</c>.
/// Aquí se prueba la mitad que depende de la base: que la negativa lanza, con su motivo, y no escribe.
/// </para>
/// <para>
/// Y los controles negativos de la autoverificación: sin la línea Inbound del Tenant TCE, sin el marcador de Tenant TEC
/// participante en un Tenant TEC, sin el CIF del Tenant propietario en un Tenant TEC o con un CIF en el Tenant TCE,
/// <c>MedirAsync</c> da la discrepancia, sin el valor del CIF, e <see cref="InboundDemoAdministrativa.Informar"/> devuelve 1.
/// </para>
/// <para>
/// Y las negativas del núcleo que declara el CIF (<see cref="ParticipanteTecDemoSeeder.DeclararCifsTenantsTecAsync"/>), con
/// la identidad de bootstrap: un Tenant TEC sin marcador de datos de demo, un nombre de Tenant TEC repetido y un CIF
/// determinista ya declarado en otro Tenant se niegan sin escribir ninguna fila.
/// </para>
/// </summary>
public class InboundDemoAdministrativaNegativasTests
{
    private const string Dominio = InboundDemoAdministrativaFixture.Dominio;

    [Fact]
    public async Task Un_nombre_del_lote_ocupado_por_un_Tenant_sin_marcador_de_demo_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantTce, conMarcador: false);

        await SeNiegaSinEscribirAsync(
            arnes, "*sin el marcador de datos de demo*",
            antes => antes["Tenants del lote"].Should().Be(1, "control positivo: el instrumento ve el Tenant que ocupa el nombre"));
    }

    [Fact]
    public async Task Un_Tenant_del_lote_con_datos_de_otra_version_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var moncayo = await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantMoncayo, conMarcador: true);

        // Otra versión: el Tenant TEC tiene una Empresa, pero ninguna con el CIF que esta versión le da.
        var deOtraVersion = DatosPruebaSeeder.GenerarCifValido(9_912_345);
        deOtraVersion.Should().NotBe(InboundDemoSeeder.CifDeTec(0), "control: el CIF que se pone no es el que esta versión espera");
        await arnes.EnTenantAsync(moncayo, async (db, _) =>
        {
            db.Empresas.Add(new CaeManager.Domain.Empresas.Empresa("Montajes de otra versión S.L.", deOtraVersion));
            return await db.SaveChangesAsync();
        });

        await SeNiegaSinEscribirAsync(
            arnes, "*datos de otra versión*",
            antes =>
            {
                antes["Tenants del lote"].Should().Be(1, "control positivo: el Tenant del lote existe y los otros tres están pendientes");
                antes["Empresas del lote"].Should().Be(1, "control positivo: el instrumento ve la Empresa de otra versión");
            });
    }

    [Fact]
    public async Task Una_fecha_de_demostracion_pasada_con_algo_pendiente_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var hoy = DiaDeNegocio.Hoy();

        await SeNiegaSinEscribirAsync(
            arnes, "*es anterior a hoy*no escribe nada*",
            antes => antes["Tenants del lote"].Should().Be(0, "control: no hay nada sembrado, así que todo el lote está pendiente"),
            fecha: hoy.AddDays(-1), hoy: hoy);
    }

    // Mutación S03: incluir el lote de volumen desde la vía administrativa de la demo.
    [Fact]
    public async Task Un_nombre_de_volumen_sin_marcador_no_bloquea_la_demo_administrativa()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await CrearTenantAsync(arnes, InboundVolumenSeeder.NombreTenantTce, conMarcador: false);
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var resultado = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            resultado.Discrepancias.Should().BeEmpty();
            resultado.Tenants.Select(t => t.Nombre).Should().BeEquivalentTo(InboundDemoSeeder.NombresTenants);
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    [Fact]
    public async Task Una_cuenta_del_lote_que_pertenece_a_otro_Tenant_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var ajeno = await CrearTenantAsync(arnes, "Tenant ajeno a la demo Inbound (prueba)", conMarcador: false);
        var correo = InboundDemoAdministrativa.CuentasDe(Dominio).AdministradorTce;

        using (var ambito = arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(ajeno))
        {
            var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = new ApplicationUser { UserName = correo, Email = correo, NombreCompleto = correo, TenantId = ajeno };
            (await userManager.CreateAsync(cuenta)).Succeeded.Should().BeTrue("control: la cuenta ajena se crea");
        }

        await SeNiegaSinEscribirAsync(
            arnes, "*NO pertenecen al Tenant que les corresponde*",
            antes =>
            {
                antes["Cuentas del lote"].Should().Be(1, "control positivo: el instrumento ve la cuenta ajena con el correo del lote");
                antes["Tenants del lote"].Should().Be(0);
            });
    }

    [Fact]
    public async Task Un_Tenant_del_lote_con_tipos_de_documento_de_salud_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tce = await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantTce, conMarcador: true);

        // Otra versión (la de Development): el catálogo entero, con los tipos que revelan salud (D7).
        await arnes.EnTenantAsync(tce, async (db, _) =>
        {
            db.TiposDocumento.AddRange(TipoDocumentoSeedData.CrearCopiasParaTenant());
            return await db.SaveChangesAsync();
        });
        var deSalud = await arnes.ComoBootstrapAsync(b => b.TiposDocumento.IgnoreQueryFilters()
            .CountAsync(t => t.TenantId == tce && t.Sensibilidad == SensibilidadDocumental.CategoriaEspecialSalud));
        deSalud.Should().BePositive("control positivo: el Tenant del lote tiene tipos de documento de salud");

        await SeNiegaSinEscribirAsync(
            arnes, "*datos de otra versión*",
            antes => antes["Tenants del lote"].Should().Be(1, "control: el Tenant TCE existe y los tres TEC están pendientes"));
    }

    [Fact]
    public async Task Un_Tenant_del_lote_con_sus_cuentas_en_otro_dominio_se_niega_sin_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tce = await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantTce, conMarcador: true);
        var deOtroDominio = InboundDemoAdministrativa.CuentasDe("otro-dominio.es").AdministradorTce;

        using (var ambito = arnes.Servicios.CreateScope())
        using (AmbitoTenantExplicito.Establecer(tce))
        {
            var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var cuenta = new ApplicationUser { UserName = deOtroDominio, Email = deOtroDominio, NombreCompleto = deOtroDominio, TenantId = tce };
            (await userManager.CreateAsync(cuenta)).Succeeded.Should().BeTrue("control: la cuenta de la primera ejecución se crea");
        }

        (await arnes.ComoBootstrapAsync(b => b.Users.IgnoreQueryFilters().CountAsync(u => u.Email == deOtroDominio && u.TenantId == tce)))
            .Should().Be(1, "control positivo: el Tenant TCE tiene su Administrador del lote en otro dominio");

        await SeNiegaSinEscribirAsync(
            arnes, "*en un dominio distinto*",
            antes => antes["Cuentas del lote"].Should().Be(0, "control: ninguna cuenta del lote en el dominio de esta ejecución"));
    }

    [Theory]
    [InlineData("Otro Tenant de demostración", true, "nombre esperado")]
    [InlineData(InboundDemoSeeder.NombreTenantTce, false, "marcador de demo")]
    public async Task La_reparacion_exige_el_nombre_y_el_marcador_del_Tenant_TCE(string nombre, bool conMarcador, string motivo)
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var id = await CrearTenantAsync(arnes, nombre, conMarcador);
        using var servicios = arnes.Servicios.CreateScope();
        var db = servicios.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        using var ambito = AmbitoTenantExplicito.Establecer(id);
        var registro = new Inbound.LoggerQueCaptura();

        var reparada = await SiembraEmpresaPropia.RepararTceInboundAsync(
            db, id, InboundDemoSeeder.NombreTenantTce, "Logística Delta Sur S.A.", "Logística Delta Sur, S.A.",
            DatosPruebaSeeder.GenerarCifValido(8_300_100), registro, CancellationToken.None);

        reparada.Should().BeFalse();
        (await db.Empresas.AnyAsync()).Should().BeFalse();
        registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(motivo));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_orden_respeta_la_edicion_del_seguro_aunque_solo_cambie_el_ambito(bool bloqueaPago)
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var opciones = InboundDemoAdministrativaFixture.Opciones(directorio);
            var registro = new Inbound.LoggerQueCaptura();
            Task<InboundDemoAdministrativa.Resultado> SembrarAsync() =>
                InboundDemoAdministrativaFixture.SembrarEnAsync(arnes, opciones, registro);

            (await SembrarAsync()).Discrepancias.Should().BeEmpty();
            var tce = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            const string cobertura = "Cobertura mínima de 600.000 € por siniestro.";
            var anterior = await arnes.EnTenantAsync(tce, async (db, _) =>
            {
                var plantilla = await db.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.ClienteEmpresarialId != null);
                var tipo = await db.TiposDocumento.SingleAsync(t => t.Nombre == "Seguro de Responsabilidad Civil");
                var seguro = plantilla.Requisitos.Single(r => r.TipoDocumentoId == tipo.Id);
                seguro.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.GeneralTec);
                seguro.Criterio.Should().Be(cobertura);
                var versionDeAlta = plantilla.Version;
                plantilla.EditarRequisito(seguro.Id, tipo, null, new AtributosRequisito(
                    OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, cobertura,
                    DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)
                { BloqueaPago = bloqueaPago });
                // Reproducimos la edición histórica que hoy el dominio impide. El guardado real
                // debe registrar el cambio de ámbito en la auditoría y renovar la versión de la plantilla.
                db.Entry(seguro).Property(r => r.AmbitoDocumento).CurrentValue = AmbitoDocumentoRequisito.EspecificoTce;
                await db.SaveChangesAsync();
                plantilla.Version.Should().NotBe(versionDeAlta);
                return (seguro.Id, plantilla.Version);
            });

            Task<Guid> ComprobarAsync() => arnes.EnTenantAsync(tce, async (db, _) =>
            {
                var plantilla = await db.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync(p => p.ClienteEmpresarialId != null);
                var seguro = plantilla.Requisitos.Single(r => r.Id == anterior.Id);
                seguro.AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
                seguro.Criterio.Should().Be(cobertura);
                seguro.BloqueaPago.Should().Be(bloqueaPago);
                return plantilla.Version;
            });

            var pasada = await SembrarAsync();
            pasada.Escribio.Should().BeFalse();
            (await ComprobarAsync()).Should().Be(anterior.Version);
            registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("No se repara el seguro"));
            pasada.Discrepancias.Should().BeEmpty();
            using var salida = new StringWriter();
            InboundDemoAdministrativa.Informar(pasada, "Production", salida, TextWriter.Null).Should().Be(0);
            salida.ToString().Should().Contain("seguro general no").And.Contain(bloqueaPago
                ? "sin reparación porque el requisito difiere del lote original"
                : "sin reparación porque se editó el requisito o su plantilla");

            var repeticion = await SembrarAsync();
            repeticion.Escribio.Should().BeFalse();
            repeticion.Discrepancias.Should().Equal(pasada.Discrepancias);
            (await ComprobarAsync()).Should().Be(anterior.Version);
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    [Fact]
    public async Task El_seguro_antiguo_intacto_es_discrepancia_hasta_que_la_orden_lo_repara_una_vez()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var opciones = InboundDemoAdministrativaFixture.Opciones(directorio);
            Task<InboundDemoAdministrativa.Resultado> SembrarAsync(bool antiguo = false) =>
                InboundDemoAdministrativaFixture.SembrarEnAsync(arnes, opciones, NullLogger.Instance, seguroAntiguo: antiguo);

            var antigua = await SembrarAsync(antiguo: true);
            antigua.Discrepancias.Should().ContainSingle().Which.Should().Contain("seguro general");
            InboundDemoAdministrativa.Informar(antigua, "Production", TextWriter.Null, TextWriter.Null).Should().Be(1);

            var reparada = await SembrarAsync();
            reparada.Escribio.Should().BeTrue();
            reparada.Discrepancias.Should().BeEmpty();
            reparada.Medido.Should().Contain(m => m.Contains("seguro general sí"));
            (await SembrarAsync()).Escribio.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    public enum CasoSeguro
    {
        SinMarcador, OtroClienteEmpresarial, Conflicto, FaltaAlta, AltaDuplicada,
        ConUsuario, ConActorReal, VersionCambiada, AmbitoCambiado
    }

    [Theory]
    [InlineData(CasoSeguro.SinMarcador, "marcador")]
    [InlineData(CasoSeguro.OtroClienteEmpresarial, "falta el requisito original o no es único")]
    [InlineData(CasoSeguro.Conflicto, "cambió durante la pasada")]
    [InlineData(CasoSeguro.FaltaAlta, "la auditoría no acredita")]
    [InlineData(CasoSeguro.AltaDuplicada, "la auditoría no acredita")]
    [InlineData(CasoSeguro.ConUsuario, "la auditoría no acredita")]
    [InlineData(CasoSeguro.ConActorReal, "la auditoría no acredita")]
    [InlineData(CasoSeguro.VersionCambiada, "la auditoría no acredita")]
    [InlineData(CasoSeguro.AmbitoCambiado, "la auditoría no acredita")]
    public async Task No_se_repara_el_seguro_sin_garantias_de_que_siga_intacto_o_con_conflicto(
        CasoSeguro caso, string motivo)
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var tce = await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantTce, caso != CasoSeguro.SinMarcador);
        var registro = new Inbound.LoggerQueCaptura();
        await arnes.EnTenantAsync(tce, async (db, servicios) =>
        {
            var cif = DatosPruebaSeeder.GenerarCifValido(caso == CasoSeguro.OtroClienteEmpresarial ? 8_300_001 : 8_300_000);
            var empresa = Empresa.CrearComoCliente("Cliente empresarial de prueba", cif, true, null, null);
            var tipo = new TipoDocumento("Seguro de Responsabilidad Civil", null, false, 24, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            var plantilla = PlantillaRequisitos.ParaExigenciasDe(empresa.Id);
            var seguro = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
                "Cobertura mínima de 600.000 € por siniestro.", DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
                caso == CasoSeguro.AmbitoCambiado ? AmbitoDocumentoRequisito.GeneralTec : AmbitoDocumentoRequisito.EspecificoTce));
            db.AddRange(empresa, tipo, plantilla);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var versionEsperada = plantilla.Version;
            // Solo la preparación puede alterar la auditoría. La reparación sigue bajo la identidad de tráfico.
            await using var preparacion = servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
            var altas = preparacion.RegistrosAuditoria.Where(r => r.EntidadTipo == nameof(RequisitoPlantilla)
                && r.EntidadId == seguro.Id && r.Accion == "Creado");
            switch (caso)
            {
                case CasoSeguro.FaltaAlta:
                    (await altas.ExecuteDeleteAsync()).Should().Be(1);
                    break;
                case CasoSeguro.AltaDuplicada:
                    // Si solo falta un alta, también falta su JSON. Con tres altas solo falla el recuento.
                    var alta = await altas.SingleAsync();
                    preparacion.RegistrosAuditoria.Add(new RegistroAuditoria(
                        alta.EntidadTipo, alta.EntidadId, alta.Accion, null, alta.DatosDespues, null, alta.TipoActor));
                    await preparacion.SaveChangesAsync();
                    break;
                case CasoSeguro.ConUsuario:
                    (await altas.ExecuteUpdateAsync(s => s.SetProperty(r => r.UsuarioId, Guid.NewGuid()))).Should().Be(1);
                    break;
                case CasoSeguro.ConActorReal:
                    (await altas.ExecuteUpdateAsync(s => s.SetProperty(r => r.ActorRealUsuarioId, Guid.NewGuid()))).Should().Be(1);
                    break;
                case CasoSeguro.VersionCambiada:
                    versionEsperada = Guid.NewGuid();
                    (await db.PlantillasRequisitos.Where(p => p.Id == plantilla.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Version, versionEsperada))).Should().Be(1);
                    break;
                case CasoSeguro.AmbitoCambiado:
                    // Dejar el ámbito reparable para que solo el JSON del alta delate el cambio.
                    (await db.RequisitosPlantilla.Where(r => r.Id == seguro.Id)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.AmbitoDocumento, AmbitoDocumentoRequisito.EspecificoTce))).Should().Be(1);
                    break;
            }

            if (caso == CasoSeguro.Conflicto)
                // El UPDATE de la raíz usa una versión obsoleta y PostgreSQL no actualiza ninguna fila.
                db.SavingChanges += (_, _) => db.ChangeTracker.Entries<PlantillaRequisitos>().Single()
                    .Property(p => p.Version).OriginalValue = Guid.NewGuid();
            else
                db.SavingChanges += (_, _) => throw new InvalidOperationException("La reparación no debe intentar guardar cambios.");

            (await InboundDemoSeeder.RepararSeguroAsync(db, tce, registro, CancellationToken.None)).Should().BeFalse();
            registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(motivo));
            db.ChangeTracker.Clear();
            (await db.PlantillasRequisitos.SingleAsync()).Version.Should().Be(versionEsperada);
            (await db.RequisitosPlantilla.SingleAsync()).AmbitoDocumento.Should().Be(AmbitoDocumentoRequisito.EspecificoTce);
            return true;
        });
    }

    [Fact]
    public async Task La_orden_cuenta_la_reparacion_y_avisa_sin_reponer_una_Empresa_propia_dada_de_baja()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var opciones = InboundDemoAdministrativaFixture.Opciones(directorio);
            var registro = new Inbound.LoggerQueCaptura();
            Task<InboundDemoAdministrativa.Resultado> SembrarAsync() =>
                InboundDemoAdministrativaFixture.SembrarEnAsync(arnes, opciones, registro);

            (await SembrarAsync()).Discrepancias.Should().BeEmpty();
            var tce = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            using var servicios = arnes.Servicios.CreateScope();
            await using var db = servicios.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
            using (AmbitoTenantExplicito.Establecer(tce))
                (await db.Empresas.Where(e => e.EsPropia).ExecuteDeleteAsync()).Should().Be(1);

            var reparacion = await SembrarAsync();
            reparacion.Escribio.Should().BeTrue("solo faltaba la Empresa propia del Tenant TCE");
            reparacion.Discrepancias.Should().BeEmpty();
            reparacion.Medido.Should().Contain(m => m.Contains("Empresas propias vivas 1"));

            // Se dejan libres el CIF y ambas razones sociales para que solo la baja impida el alta.
            using (AmbitoTenantExplicito.Establecer(tce))
            {
                var propia = await db.Empresas.SingleAsync(e => e.EsPropia);
                propia.Actualizar("Empresa propia retirada S.A.", DatosPruebaSeeder.GenerarCifValido(9_912_345));
                propia.MarcarComoEliminado(Guid.NewGuid());
                await db.SaveChangesAsync();
            }

            var baja = await SembrarAsync();
            baja.Escribio.Should().BeFalse();
            baja.Discrepancias.Should().ContainSingle().Which.Should().Contain("Empresa propia del Tenant TCE: medido 0, esperado 1");
            registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains("Empresa propia dada de baja"));
            using (AmbitoTenantExplicito.Establecer(tce))
                (await db.Empresas.AnyAsync(e => e.EsPropia)).Should().BeFalse();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    [Fact]
    public async Task Sin_la_linea_Inbound_la_autoverificacion_da_la_discrepancia_e_Informar_devuelve_1()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var resultado = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            resultado.Discrepancias.Should().BeEmpty("control positivo: recién sembrado, el lote cuadra");

            var tce = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            var borradas = await arnes.ComoBootstrapAsync(async b =>
            {
                using (AmbitoTenantExplicito.Establecer(tce))
                    return await b.ProductosContratados.IgnoreQueryFilters()
                        .Where(p => p.TenantId == tce && p.Linea == LineaProductoContratado.Inbound)
                        .ExecuteDeleteAsync();
            });
            borradas.Should().Be(1, "control: se borra la línea Inbound que la siembra contrató, y solo esa");

            var cifsDelLote = await arnes.ComoBootstrapAsync(b => ParticipanteTecDemoSeeder.CifsDelLoteAsync(b, CancellationToken.None));
            IReadOnlyList<string> medido, discrepancias;
            using (var ambito = arnes.Servicios.CreateScope())
            {
                var sp = ambito.ServiceProvider;
                (_, medido, discrepancias) = await InboundDemoAdministrativa.MedirAsync(
                    sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
                    InboundDemoAdministrativa.CuentasDe(Dominio), cifsDelLote, CancellationToken.None);
            }

            discrepancias.Should().ContainSingle("solo falta la línea Inbound")
                .Which.Should().Contain(InboundDemoSeeder.NombreTenantTce).And.Contain("línea Inbound vigente");

            using var salida = new StringWriter();
            using var errores = new StringWriter();
            var codigo = InboundDemoAdministrativa.Informar(
                resultado with { Medido = medido, Discrepancias = discrepancias }, "Production", salida, errores);

            codigo.Should().Be(1, "un lote que no cuadra termina el modo con 1");
            errores.ToString().Should().Contain("Autoverificación FALLIDA").And.Contain("línea Inbound vigente");
            salida.ToString().Should().NotContain("el lote es el que la siembra declara");

            // Hallazgo 5 de la ronda 1: el Tenant TCE sin su línea cuenta como pendiente, así que repetir la orden la contrata.
            var reanudacion = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            reanudacion.Escribio.Should().BeTrue("faltaba la línea Inbound del Tenant TCE");
            reanudacion.Discrepancias.Should().BeEmpty("la repetición vuelve a contratar la línea y el lote cuadra");
            reanudacion.Cuentas.Should().OnlyContain(c => !c.ContrasenaEntregada, "las cuentas ya existían");
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>
    /// D3 en un lote ya sembrado antes de que existiera el marcador: sin el marcador de Tenant TEC participante en un Tenant
    /// TEC, la autoverificación da la discrepancia e <see cref="InboundDemoAdministrativa.Informar"/> devuelve 1; repetir la
    /// orden lo pone, cuenta como escritura y el lote vuelve a cuadrar.
    /// </summary>
    [Fact]
    public async Task Sin_el_marcador_de_Tenant_TEC_la_autoverificacion_da_la_discrepancia_y_repetir_la_orden_lo_pone()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var resultado = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            resultado.Discrepancias.Should().BeEmpty("control positivo: recién sembrado, el lote cuadra");

            // Superusuario: el trigger proteger_es_participante_tec le deja quitar el marcador, como en un lote anterior a D3.
            var desmarcados = await arnes.ComoBootstrapAsync(b => b.Tenants.IgnoreQueryFilters()
                .Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo && t.EsParticipanteTec)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.EsParticipanteTec, false)));
            desmarcados.Should().Be(1, "control: se quita el marcador de un Tenant TEC que la siembra marcó, y solo de ese");

            var cifsDelLote = await arnes.ComoBootstrapAsync(b => ParticipanteTecDemoSeeder.CifsDelLoteAsync(b, CancellationToken.None));
            IReadOnlyList<string> medido, discrepancias;
            using (var ambito = arnes.Servicios.CreateScope())
            {
                var sp = ambito.ServiceProvider;
                (_, medido, discrepancias) = await InboundDemoAdministrativa.MedirAsync(
                    sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
                    InboundDemoAdministrativa.CuentasDe(Dominio), cifsDelLote, CancellationToken.None);
            }

            discrepancias.Should().ContainSingle("solo falta el marcador de Tenant TEC participante")
                .Which.Should().Contain(InboundDemoSeeder.NombreTenantMoncayo).And.Contain("marcador de Tenant TEC participante");

            using var salida = new StringWriter();
            using var errores = new StringWriter();
            InboundDemoAdministrativa.Informar(resultado with { Medido = medido, Discrepancias = discrepancias }, "Production", salida, errores)
                .Should().Be(1, "un lote que no cuadra termina el modo con 1");

            var reanudacion = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            reanudacion.Escribio.Should().BeTrue("esta ejecución ha puesto el marcador de Tenant TEC participante");
            reanudacion.Discrepancias.Should().BeEmpty("la repetición vuelve a marcar el Tenant TEC y el lote cuadra");

            var marcados = await arnes.ComoBootstrapAsync(b => b.Tenants.IgnoreQueryFilters()
                .Where(t => t.EsParticipanteTec).Select(t => t.Nombre).ToListAsync());
            marcados.Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>
    /// DN-1 en un lote ya sembrado sin el CIF del Tenant propietario: sin la fila de un Tenant TEC, la autoverificación da
    /// «medido ninguno, esperado el de la siembra», sin el valor del CIF, e <see cref="InboundDemoAdministrativa.Informar"/>
    /// devuelve 1; repetir la orden lo vuelve a declarar, cuenta como escritura y el lote vuelve a cuadrar.
    /// </summary>
    [Fact]
    public async Task Sin_el_CIF_de_un_Tenant_TEC_la_autoverificacion_da_la_discrepancia_y_repetir_la_orden_lo_declara()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var resultado = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            resultado.Discrepancias.Should().BeEmpty("control positivo: recién sembrado, el lote cuadra");

            // Superusuario: ningún rol de la aplicación borra en CifsPropietarioTenant; la identidad de bootstrap sí.
            var moncayo = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantMoncayo);
            var borradas = await arnes.ComoBootstrapAsync(async b =>
            {
                using (AmbitoTenantExplicito.Establecer(moncayo))
                    return await b.CifsPropietarioTenant.Where(c => c.TenantId == moncayo).ExecuteDeleteAsync();
            });
            borradas.Should().Be(1, "control: se borra la fila del CIF que la siembra declaró para el Tenant TEC, y solo esa");

            var (medido, discrepancias) = await MedirAsync(arnes);

            discrepancias.Should().ContainSingle("solo falta el CIF del Tenant propietario de un Tenant TEC")
                .Which.Should().Contain(InboundDemoSeeder.NombreTenantMoncayo).And.Contain("CIF del Tenant propietario")
                .And.Contain("medido ninguno, esperado el de la siembra");
            NoContieneNingunCif(discrepancias.Concat(medido));

            using var salida = new StringWriter();
            using var errores = new StringWriter();
            InboundDemoAdministrativa.Informar(resultado with { Medido = medido, Discrepancias = discrepancias }, "Production", salida, errores)
                .Should().Be(1, "un lote que no cuadra termina el modo con 1");
            NoContieneNingunCif([salida.ToString(), errores.ToString()]);

            var reanudacion = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            reanudacion.Escribio.Should().BeTrue("esta ejecución ha vuelto a declarar el CIF del Tenant TEC");
            reanudacion.Discrepancias.Should().BeEmpty("la repetición vuelve a declarar el CIF y el lote cuadra");
            (await CifsDeclaradosAsync(arnes)).Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>
    /// Un CIF del Tenant propietario en el Tenant TCE, que la siembra no declara: la autoverificación da «medido otro,
    /// esperado ninguno», sin el valor del CIF, e <see cref="InboundDemoAdministrativa.Informar"/> devuelve 1.
    /// </summary>
    [Fact]
    public async Task Un_CIF_en_el_Tenant_TCE_da_la_discrepancia_sin_el_valor()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var resultado = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            resultado.Discrepancias.Should().BeEmpty("control positivo: recién sembrado, el lote cuadra");

            var tce = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            var cifDelTce = await arnes.ComoBootstrapAsync(async b =>
            {
                using (AmbitoTenantExplicito.Establecer(tce))
                {
                    var propia = await b.Empresas.SingleAsync(e => e.EsPropia);
                    var cif = propia.Cif ?? throw new InvalidOperationException("La Empresa propia del Tenant TCE carece de CIF.");
                    b.CifsPropietarioTenant.Add(CaeManager.Domain.Tenants.CifPropietarioTenant.Declarar(tce, cif));
                    await b.SaveChangesAsync();
                    return cif;
                }
            });
            (await CifsDeclaradosAsync(arnes)).Should().Contain(InboundDemoSeeder.NombreTenantTce,
                "control positivo: el Tenant TCE tiene ahora un CIF del Tenant propietario");

            var (medido, discrepancias) = await MedirAsync(arnes);

            discrepancias.Should().ContainSingle("solo sobra el CIF del Tenant TCE")
                .Which.Should().Contain(InboundDemoSeeder.NombreTenantTce).And.Contain("CIF del Tenant propietario")
                .And.Contain("medido otro, esperado ninguno");
            NoContieneNingunCif(discrepancias.Concat(medido), cifDelTce);

            using var salida = new StringWriter();
            using var errores = new StringWriter();
            InboundDemoAdministrativa.Informar(resultado with { Medido = medido, Discrepancias = discrepancias }, "Production", salida, errores)
                .Should().Be(1, "un lote que no cuadra termina el modo con 1");
            NoContieneNingunCif([salida.ToString(), errores.ToString()], cifDelTce);
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>
    /// Hallazgo 3 de la ronda 2: el núcleo comprueba los tres Tenants TEC uno a uno antes de escribir en ninguno. Con uno sin
    /// marcador de datos de demo se niega con ese motivo y no declara el CIF de los otros dos.
    /// </summary>
    [Fact]
    public async Task Un_Tenant_TEC_sin_marcador_de_demo_no_deja_declarar_ningun_CIF()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantMoncayo, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantRibera, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantSomontano, conMarcador: false);

        var declarar = () => arnes.ComoBootstrapAsync(b =>
            ParticipanteTecDemoSeeder.DeclararCifsTenantsTecAsync(b, NullLogger.Instance, CancellationToken.None));

        await declarar.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*«{InboundDemoSeeder.NombreTenantSomontano}» no tiene el marcador de datos de demo*");
        (await CifsDeclaradosAsync(arnes)).Should().BeEmpty("la negativa va antes de escribir en ninguno de los tres");
    }

    /// <summary>
    /// Hallazgo 3 de la ronda 2 (y 2 de la ronda 3): <c>Tenants.Nombre</c> no es único. Con los tres Tenants TEC de la demo,
    /// todos con marcador, y uno de ellos repetido, el núcleo se niega con el motivo del nombre repetido, que nombra el Tenant
    /// y cuántos hay, sin el valor del CIF, y no escribe ninguna fila. Tomar el primero con ese nombre, o contar filas,
    /// declararía el CIF en uno de los dos sin decir nada.
    /// </summary>
    [Fact]
    public async Task Un_nombre_de_Tenant_TEC_repetido_no_deja_declarar_ningun_CIF()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantMoncayo, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantMoncayo, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantRibera, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantSomontano, conMarcador: true);
        (await arnes.ComoBootstrapAsync(b => b.Tenants.CountAsync(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo
                && t.DatosDemoCompletadosEnUtc != null)))
            .Should().Be(2, "control: el Tenant TEC repetido está dos veces, las dos con marcador; los otros dos, una");

        var declarar = () => arnes.ComoBootstrapAsync(b =>
            ParticipanteTecDemoSeeder.DeclararCifsTenantsTecAsync(b, NullLogger.Instance, CancellationToken.None));

        var negativa = (await declarar.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"Hay 2 Tenants con el nombre «{InboundDemoSeeder.NombreTenantMoncayo}»*")).Which;
        NoContieneNingunCif([negativa.Message]);
        (await CifsDeclaradosAsync(arnes)).Should().BeEmpty("la negativa va antes de escribir en ninguno de los tres");
    }

    /// <summary>
    /// Hallazgo 4 de la ronda 2: un CIF determinista de la demo ya declarado como el de otro Tenant chocaría con el índice
    /// único de <c>Cif</c> (23505) a mitad del lote. El núcleo lo comprueba antes, se niega con un mensaje que nombra el
    /// Tenant de la demo que choca y qué hacer, sin el valor del CIF, y no escribe ninguna fila.
    /// </summary>
    [Fact]
    public async Task Un_CIF_de_la_demo_ya_declarado_en_otro_Tenant_se_niega_sin_escribir_y_sin_el_valor()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantMoncayo, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantRibera, conMarcador: true);
        await CrearTenantAsync(arnes, InboundDemoSeeder.NombreTenantSomontano, conMarcador: true);
        var ajeno = await CrearTenantAsync(arnes, "Tenant ajeno con el CIF de la demo (prueba)", conMarcador: false);
        var cifDeRibera = ParticipanteTecDemoSeeder.CifDeclaradoDe(InboundDemoSeeder.NombreTenantRibera);
        await arnes.ComoBootstrapAsync(async b =>
        {
            using (AmbitoTenantExplicito.Establecer(ajeno))
            {
                b.Empresas.Add(new CaeManager.Domain.Empresas.Empresa("Empresa propia ajena a la demo", cifDeRibera));
                b.CifsPropietarioTenant.Add(CaeManager.Domain.Tenants.CifPropietarioTenant.Declarar(ajeno, cifDeRibera));
                return await b.SaveChangesAsync();
            }
        });

        var declarar = () => arnes.ComoBootstrapAsync(b =>
            ParticipanteTecDemoSeeder.DeclararCifsTenantsTecAsync(b, NullLogger.Instance, CancellationToken.None));

        var negativa = (await declarar.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*«{InboundDemoSeeder.NombreTenantRibera}»*{ajeno}*")).Which;
        NoContieneNingunCif([negativa.Message]);
        (await CifsDeclaradosAsync(arnes)).Should().BeEquivalentTo(["Tenant ajeno con el CIF de la demo (prueba)"],
            "la negativa va antes de escribir: ninguno de los tres Tenants TEC tiene CIF, y el ajeno conserva el suyo");
    }

    /// <summary>
    /// Ronda 3, hallazgo ALTA: con CIF pendientes, el núcleo escribe sobre el contexto de bootstrap real
    /// (<see cref="FabricaContextoDeBootstrap.Crear"/>, con <c>EnableRetryOnFailure</c>, el mismo del arranque de Development,
    /// de la vía administrativa y del arnés). Una transacción abierta fuera de la estrategia de ejecución lanzaría «does not
    /// support user-initiated transactions»; dentro, como en <c>PilotoOutboundSeeder</c>, declara los tres CIF de una vez.
    /// </summary>
    [Fact]
    public async Task Con_CIF_pendientes_el_nucleo_los_declara_sobre_el_contexto_de_bootstrap_con_reintentos()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        foreach (var nombre in ParticipanteTecDemoSeeder.NombresTenantsTec)
        {
            var id = await CrearTenantAsync(arnes, nombre, conMarcador: true);
            await arnes.EnTenantAsync(id, async (db, _) =>
            {
                db.Empresas.Add(new CaeManager.Domain.Empresas.Empresa(nombre, ParticipanteTecDemoSeeder.CifDeclaradoDe(nombre)));
                return await db.SaveChangesAsync();
            });
        }
        (await CifsDeclaradosAsync(arnes)).Should().BeEmpty("control: los tres CIF están pendientes");

        int declarados;
        using (var ambito = arnes.Servicios.CreateScope())
        await using (var bootstrap = ambito.ServiceProvider.GetRequiredService<FabricaContextoDeBootstrap>().Crear())
        {
            bootstrap.Database.CreateExecutionStrategy().RetriesOnFailure.Should().BeTrue(
                "control del instrumento: el contexto de bootstrap real reintenta, que es lo que rechaza una transacción abierta fuera de la estrategia");
            declarados = await ParticipanteTecDemoSeeder.DeclararCifsTenantsTecAsync(bootstrap, NullLogger.Instance, CancellationToken.None);
        }

        declarados.Should().Be(3);
        (await CifsDeclaradosAsync(arnes)).Should().BeEquivalentTo(ParticipanteTecDemoSeeder.NombresTenantsTec);
        var cifsDelLote = await arnes.ComoBootstrapAsync(b => ParticipanteTecDemoSeeder.CifsDelLoteAsync(b, CancellationToken.None));
        cifsDelLote.Should().HaveCount(3).And.OnlyContain(c => c.Value, "cada Tenant TEC tiene el CIF determinista de la siembra");
    }

    /// <summary>La autoverificación sobre la base de <paramref name="arnes"/>, con el CIF leído con la identidad de bootstrap.</summary>
    private static async Task<(IReadOnlyList<string> Medido, IReadOnlyList<string> Discrepancias)> MedirAsync(ArnesPilotoOutbound arnes)
    {
        var cifsDelLote = await arnes.ComoBootstrapAsync(b => ParticipanteTecDemoSeeder.CifsDelLoteAsync(b, CancellationToken.None));
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var (_, medido, discrepancias) = await InboundDemoAdministrativa.MedirAsync(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
            InboundDemoAdministrativa.CuentasDe(Dominio), cifsDelLote, CancellationToken.None);
        return (medido, discrepancias);
    }

    /// <summary>Los nombres de los Tenants con fila en <c>CifsPropietarioTenant</c>, con la identidad de bootstrap.</summary>
    private static Task<List<string>> CifsDeclaradosAsync(ArnesPilotoOutbound arnes) =>
        arnes.ComoBootstrapAsync(b => b.CifsPropietarioTenant
            .Join(b.Tenants, c => c.TenantId, t => t.Id, (c, t) => t.Nombre)
            .ToListAsync());

    /// <summary>Ningún texto lleva el valor de un CIF de la demo (ni <paramref name="otros"/>), en bruto o normalizado.</summary>
    private static void NoContieneNingunCif(IEnumerable<string> textos, params string[] otros)
    {
        var cifs = ParticipanteTecDemoSeeder.NombresTenantsTec.Select(ParticipanteTecDemoSeeder.CifDeclaradoDe).Concat(otros)
            .SelectMany(c => new[] { c, ValidadorIdentificacion.Normalizar(c) })
            .Distinct()
            .ToList();
        cifs.Should().NotBeEmpty("control del instrumento: hay CIF que buscar");
        foreach (var texto in textos)
            foreach (var cif in cifs)
                texto.Should().NotContain(cif, "lo que la autoverificación y la negativa dicen nunca lleva el valor del CIF");
    }

    /// <summary>
    /// Lanza la siembra en un directorio de credenciales vacío y comprueba que se niega con <paramref name="motivo"/> y que la
    /// base, el directorio, el almacén y el espía de correo quedan como estaban. <paramref name="controlAntes"/> afirma sobre
    /// el recuento previo que el instrumento ve el estado preparado.
    /// </summary>
    private static async Task SeNiegaSinEscribirAsync(
        ArnesPilotoOutbound arnes, string motivo, Action<Dictionary<string, int>> controlAntes,
        DateOnly? fecha = null, DateOnly? hoy = null)
    {
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-credenciales-").FullName;
        try
        {
            var opciones = InboundDemoAdministrativaFixture.Opciones(directorio) with
            {
                FechaDemostracion = fecha ?? ArnesPilotoOutbound.FechaDemostracion(),
            };
            var antes = await RecuentoAsync(arnes, directorio);
            controlAntes(antes);

            var siembra = () => InboundDemoAdministrativaFixture.SembrarEnAsync(arnes, opciones, NullLogger.Instance, hoy);
            var negativa = (await siembra.Should().ThrowAsync<InvalidOperationException>().WithMessage(motivo)).Which;

            (await RecuentoAsync(arnes, directorio)).Should().BeEquivalentTo(antes,
                "la negativa va antes de crear el fichero de credenciales, una cuenta o un Tenant: no se escribe nada");
            arnes.Correo.Intentos.Should().BeEmpty();
            InboundDemoAdministrativa.MensajeDeInterrupcion(negativa).Should().Contain(negativa.Message,
                "lo que el modo imprime al salir con 1 lleva el motivo de la negativa");
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    private static async Task<Guid> CrearTenantAsync(ArnesPilotoOutbound arnes, string nombre, bool conMarcador)
    {
        var tenant = new CaeManager.Domain.Tenants.Tenant(nombre, CaeManager.Domain.Tenants.PerfilVocabularioTenant.ClienteDirecto);
        if (conMarcador)
            tenant.MarcarDatosDemoCompletados();

        await arnes.ComoBootstrapAsync(async b =>
        {
            using (AmbitoTenantExplicito.Establecer(tenant.Id))
            {
                b.Tenants.Add(tenant);
                return await b.SaveChangesAsync();
            }
        });
        return tenant.Id;
    }

    /// <summary>Lo que la siembra podría escribir, contado con la identidad de bootstrap y sin filtros (también lo eliminado).</summary>
    private static async Task<Dictionary<string, int>> RecuentoAsync(ArnesPilotoOutbound arnes, string directorio)
    {
        var recuento = await arnes.ComoBootstrapAsync(async b =>
        {
            var nombres = InboundDemoSeeder.NombresTenants.ToList();
            var ids = await b.Tenants.Where(t => nombres.Contains(t.Nombre)).Select(t => t.Id).ToListAsync();
            var correos = InboundDemoAdministrativa.CuentasDe(Dominio).Todas.ToList();

            return new Dictionary<string, int>
            {
                ["Tenants del lote"] = ids.Count,
                ["Tenants en total"] = await b.Tenants.CountAsync(),
                ["Cuentas del lote"] = await b.Users.IgnoreQueryFilters().CountAsync(u => correos.Contains(u.Email!)),
                ["Cuentas en total"] = await b.Users.IgnoreQueryFilters().CountAsync(),
                ["Empresas del lote"] = await b.Empresas.IgnoreQueryFilters().CountAsync(e => ids.Contains(e.TenantId)),
                ["Empresas en total"] = await b.Empresas.IgnoreQueryFilters().CountAsync(),
                ["Trabajadores en total"] = await b.Trabajadores.IgnoreQueryFilters().CountAsync(),
                ["Documentos en total"] = await b.Documentos.IgnoreQueryFilters().CountAsync(),
                ["Tipos de documento en total"] = await b.TiposDocumento.IgnoreQueryFilters().CountAsync(),
                ["Contratos de acceso en total"] = await b.ContratosAcceso.IgnoreQueryFilters().CountAsync(),
                ["Productos contratados en total"] = await b.ProductosContratados.IgnoreQueryFilters().CountAsync(),
            };
        });

        recuento["Ficheros de credenciales"] = Directory.EnumerateFiles(directorio).Count();
        recuento["Ficheros en el almacén"] = arnes.FicherosEnElAlmacen();
        return recuento;
    }
}
