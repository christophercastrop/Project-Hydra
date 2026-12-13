using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.EvidenciasInbound;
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
/// Una base nueva con la composición real (la del arnés del piloto Outbound: tráfico como cae_app_runtime, almacén en disco y
/// un espía de <see cref="IEmailService"/>), el lote de staging sembrado por <see cref="InboundDemoAdministrativa"/> y, encima,
/// el modo <c>--emitir-credenciales-demo-inbound</c> dos veces: la primera añade, la segunda no escribe nada.
/// </summary>
public sealed class CredencialesDemoInboundAdministrativaFixture : IAsyncLifetime
{
    internal ArnesPilotoOutbound Arnes { get; private set; } = null!;
    internal CredencialesDemoInboundAdministrativa.Resultado Primera { get; private set; } = null!;
    internal CredencialesDemoInboundAdministrativa.Resultado Segunda { get; private set; } = null!;
    internal LoggerDeCaptura LogPrimera { get; } = new();
    internal string SalidaPrimera { get; private set; } = string.Empty;
    internal string SalidaSegunda { get; private set; } = string.Empty;
    internal int CodigoPrimera { get; private set; }
    internal int CodigoSegunda { get; private set; }
    internal string ContenidoFichero { get; private set; } = string.Empty;
    internal Instantanea AntesDeEmitir { get; private set; } = null!;
    internal Instantanea TrasLaPrimera { get; private set; } = null!;
    internal Instantanea TrasLaSegunda { get; private set; } = null!;
    internal string Directorio { get; } = Directory.CreateTempSubdirectory("inbound-credenciales-demo-").FullName;
    internal int FicherosTrasLaSegunda { get; private set; }

    internal static CredencialesDemoInboundAdministrativa.Opciones Opciones(string directorio, string? dominio = null) =>
        new(dominio ?? InboundDemoAdministrativaFixture.Dominio, directorio, "Production");

    public async Task InitializeAsync()
    {
        Arnes = await ArnesPilotoOutbound.CrearAsync();
        var lote = await InboundDemoAdministrativaFixture.SembrarEnAsync(
            Arnes, InboundDemoAdministrativaFixture.Opciones(Directorio), NullLogger.Instance);
        lote.Discrepancias.Should().BeEmpty("control positivo: el lote de staging está sembrado entero");

        AntesDeEmitir = await Instantanea.TomarAsync(Arnes);
        Primera = await EmitirEnAsync(Arnes, Opciones(Directorio), LogPrimera);
        (CodigoPrimera, SalidaPrimera) = Informar(Primera);
        ContenidoFichero = await File.ReadAllTextAsync(Primera.FicheroCredenciales!);
        TrasLaPrimera = await Instantanea.TomarAsync(Arnes);

        var ficheros = Directory.GetFiles(Directorio).Length;
        Segunda = await EmitirEnAsync(Arnes, Opciones(Directorio), NullLogger.Instance);
        (CodigoSegunda, SalidaSegunda) = Informar(Segunda);
        TrasLaSegunda = await Instantanea.TomarAsync(Arnes);
        FicherosTrasLaSegunda = Directory.GetFiles(Directorio).Length - ficheros;
    }

    internal static async Task<CredencialesDemoInboundAdministrativa.Resultado> EmitirEnAsync(
        ArnesPilotoOutbound arnes, CredencialesDemoInboundAdministrativa.Opciones opciones, ILogger logger)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        return await CredencialesDemoInboundAdministrativa.EjecutarAsync(
            sp.GetRequiredService<CaeManagerDbContext>(), sp.GetRequiredService<UserManager<ApplicationUser>>(),
            sp.GetRequiredService<IFileStorageService>(), new EntornoDePrueba("Production"), opciones, DiaDeNegocio.Hoy(), logger,
            CancellationToken.None);
    }

    private static (int Codigo, string Salida) Informar(CredencialesDemoInboundAdministrativa.Resultado resultado)
    {
        using var salida = new StringWriter();
        using var errores = new StringWriter();
        var codigo = CredencialesDemoInboundAdministrativa.Informar(resultado, "Production", salida, errores);
        return (codigo, salida + errores.ToString());
    }

    public async Task DisposeAsync()
    {
        await Arnes.DisposeAsync();
        if (Directory.Exists(Directorio))
            Directory.Delete(Directorio, recursive: true);
    }
}

/// <summary>
/// Lo que el modo no debe cambiar y lo que añade, medido en el ámbito de cada Tenant propietario: las cuentas del Tenant TCE con
/// su sello de concurrencia (cambia con cualquier actualización de Identity), los Documentos del Tenant TEC con sus fechas y su
/// archivo, y los recuentos de las tablas que el modo escribe.
/// </summary>
internal sealed record Instantanea(
    IReadOnlyDictionary<Guid, string?> SellosCuentasTce, IReadOnlyList<string> DocumentosTec,
    int Evidencias, int Credenciales, int AsignacionesCentro, int CuentasTce, int Auditoria, int AceptacionesTerminos)
{
    public static async Task<Instantanea> TomarAsync(ArnesPilotoOutbound arnes)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var tenants = await db.Tenants
            .Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce || t.Nombre == InboundDemoSeeder.NombreTenantMoncayo)
            .ToDictionaryAsync(t => t.Nombre, t => t.Id);

        IReadOnlyList<string> documentos;
        using (AmbitoTenantExplicito.Establecer(tenants[InboundDemoSeeder.NombreTenantMoncayo]))
            documentos = (await db.Documentos.Select(d => new { d.Id, d.FechaEmision, d.FechaVencimiento, d.ArchivoUrl }).ToListAsync())
                .Select(d => $"{d.Id}|{d.FechaEmision}|{d.FechaVencimiento}|{d.ArchivoUrl}").Order().ToList();

        using (AmbitoTenantExplicito.Establecer(tenants[InboundDemoSeeder.NombreTenantTce]))
            return new Instantanea(
                await db.Users.ToDictionaryAsync(u => u.Id, u => u.ConcurrencyStamp),
                documentos,
                await db.EvidenciasInbound.CountAsync(),
                await db.CredencialesAcceso.CountAsync(),
                await db.UsuariosControlAccesoCentro.CountAsync(),
                await db.Users.CountAsync(),
                await db.RegistrosAuditoria.CountAsync(),
                await db.AceptacionesTerminos.CountAsync());
    }
}

public class CredencialesDemoInboundAdministrativaTests(CredencialesDemoInboundAdministrativaFixture fixture)
    : IClassFixture<CredencialesDemoInboundAdministrativaFixture>
{
    private ArnesPilotoOutbound Arnes => fixture.Arnes;

    [Fact]
    public void La_primera_ejecucion_anade_portería_seis_evidencias_y_dos_credenciales_y_cuadra()
    {
        fixture.Primera.Discrepancias.Should().BeEmpty();
        fixture.CodigoPrimera.Should().Be(0);
        fixture.Primera.Escribio.Should().BeTrue();
        fixture.Primera.ContrasenaEntregada.Should().BeTrue();

        (fixture.TrasLaPrimera.Evidencias - fixture.AntesDeEmitir.Evidencias).Should().Be(6);
        (fixture.TrasLaPrimera.Credenciales - fixture.AntesDeEmitir.Credenciales).Should().Be(2);
        (fixture.TrasLaPrimera.AsignacionesCentro - fixture.AntesDeEmitir.AsignacionesCentro).Should().Be(1);
        (fixture.TrasLaPrimera.CuentasTce - fixture.AntesDeEmitir.CuentasTce).Should().Be(1);
        (fixture.TrasLaPrimera.AceptacionesTerminos - fixture.AntesDeEmitir.AceptacionesTerminos).Should().Be(1,
            "la cuenta de portería nace con los términos aceptados, como las cuentas del lote");
        fixture.TrasLaPrimera.Auditoria.Should().BeGreaterThan(fixture.AntesDeEmitir.Auditoria,
            "las altas dejan su fila de auditoría, como en el producto");
    }

    [Fact]
    public void Solo_anade_no_cambia_ninguna_cuenta_existente_ni_ningun_Documento_del_Tenant_TEC()
    {
        fixture.TrasLaPrimera.DocumentosTec.Should().Equal(fixture.AntesDeEmitir.DocumentosTec,
            "el original de la Seguridad Social y los demás Documentos del Tenant TEC no se corrigen");
        foreach (var (id, sello) in fixture.AntesDeEmitir.SellosCuentasTce)
            fixture.TrasLaPrimera.SellosCuentasTce[id].Should().Be(sello, "una cuenta que ya existía no se actualiza");
    }

    [Fact]
    public void La_segunda_ejecucion_no_escribe_nada_ni_el_fichero_y_sale_con_0()
    {
        fixture.Segunda.Escribio.Should().BeFalse();
        fixture.Segunda.Anadido.Should().BeEmpty();
        fixture.Segunda.FicheroCredenciales.Should().BeNull();
        fixture.Segunda.ContrasenaEntregada.Should().BeFalse();
        fixture.FicherosTrasLaSegunda.Should().Be(0);
        fixture.CodigoSegunda.Should().Be(0);
        fixture.SalidaSegunda.Should().Contain("esta ejecución no ha escrito datos");

        fixture.TrasLaSegunda.Should().BeEquivalentTo(fixture.TrasLaPrimera,
            "ningún recuento, sello de cuenta, Documento ni fila de auditoría cambia en la repetición");
    }

    [Fact]
    public void No_intenta_enviar_ningun_correo()
    {
        Arnes.Correo.Intentos.Should().BeEmpty("en staging el SMTP es real: la cuenta de portería nace sin invitación");
    }

    [Fact]
    public async Task La_contrasena_de_la_porteria_solo_esta_en_el_fichero_y_abre_la_cuenta_con_su_rol_y_su_Centro()
    {
        using var json = JsonDocument.Parse(fixture.ContenidoFichero);
        var cuenta = json.RootElement.GetProperty("cuentas").EnumerateArray().Single();
        var email = cuenta.GetProperty("email").GetString()!;
        var contrasena = cuenta.GetProperty("contrasena").GetString()!;
        email.Should().Be(CredencialesDemoInboundAdministrativa.EmailPorteria(InboundDemoAdministrativaFixture.Dominio));

        var registro = string.Join("\n", fixture.LogPrimera.Mensajes);
        registro.Should().NotBeNullOrWhiteSpace("control positivo: el registro captura los mensajes del modo");
        registro.Should().NotContain(contrasena).And.NotContain(email).And.NotContain("Laura").And.NotContain("Javier");
        fixture.SalidaPrimera.Should().NotContain(contrasena).And.Contain(email);

        using var ambito = Arnes.Servicios.CreateScope();
        var userManager = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        ApplicationUser? usuario;
        using (AmbitoIdentificacionSinTenant.Abrir())
            usuario = await userManager.FindByEmailAsync(email);
        usuario.Should().NotBeNull();
        using (AmbitoTenantExplicito.Establecer(usuario!.TenantId))
        {
            usuario.EmailConfirmed.Should().BeTrue();
            (await userManager.CheckPasswordAsync(usuario, contrasena)).Should().BeTrue();
            (await userManager.GetRolesAsync(usuario)).Should().Equal(Roles.ControlAcceso);
            (await db.AceptacionesTerminos.AnyAsync(a => a.UsuarioId == usuario.Id)).Should().BeTrue();
            (await db.UsuariosControlAccesoCentro.CountAsync(a => a.UsuarioId == usuario.Id)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Las_evidencias_copian_las_fechas_del_original_y_su_PDF_y_las_credenciales_son_de_Laura_y_Javier()
    {
        using var ambito = Arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var almacen = ambito.ServiceProvider.GetRequiredService<IFileStorageService>();
        var tceId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        // El lote fija sus fechas con el día de la demostración (InboundDemoAdministrativa: FechaDemostracion, que el arnés pone a
        // hoy + 5), no con el día en que corre el test: los colores del recorrido se miden contra ese día. Con el día de ejecución,
        // el certificado de la Seguridad Social («día de la demostración − 5») vence justo hoy y no es anterior a hoy.
        var diaDemostracion = ArnesPilotoOutbound.FechaDemostracion();

        static async Task<string> HuellaAsync(IFileStorageService almacen, string ruta)
        {
            await using var flujo = await almacen.AbrirAsync(ruta);
            using var memoria = new MemoryStream();
            await flujo.CopyToAsync(memoria);
            memoria.Length.Should().BeGreaterThan(0, "control positivo: el PDF tiene contenido");
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(memoria.ToArray())).ToLowerInvariant();
        }

        List<CaeManager.Domain.Inbound.EvidenciasInbound.EvidenciaInbound> evidencias;
        Dictionary<Guid, string> tiposTce;
        var huellasCopia = new Dictionary<Guid, string>();
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            evidencias = await db.EvidenciasInbound.Where(e => e.Estado == EstadoEvidenciaInbound.Aceptada).ToListAsync();
            evidencias.Should().HaveCount(6);
            tiposTce = await db.TiposDocumento.ToDictionaryAsync(t => t.Id, t => t.Nombre);
            foreach (var evidencia in evidencias)
                huellasCopia[evidencia.Id] = await HuellaAsync(almacen, evidencia.ArchivoUrl!);
        }

        // Cada evidencia casa, por su DocumentoOrigenId, con el Documento del Tenant TEC de su mismo tipo y sujeto: fechas copiadas,
        // huella igual a la del PDF original y a la del blob copiado.
        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            var tiposTec = await db.TiposDocumento.ToDictionaryAsync(t => t.Id, t => t.Nombre);
            var idsOrigen = evidencias.Select(e => e.DocumentoOrigenId).ToList();
            var originales = await db.Documentos.Where(d => idsOrigen.Contains(d.Id)).ToListAsync();
            originales.Should().HaveCount(6, "seis evidencias de seis originales distintos");
            foreach (var evidencia in evidencias)
            {
                var original = originales.Single(d => d.Id == evidencia.DocumentoOrigenId);
                original.TrabajadorId.Should().Be(evidencia.TrabajadorOrigenId, "el original es del mismo sujeto que la evidencia");
                original.FechaEmision.Should().Be(evidencia.FechaEmision);
                original.FechaVencimiento.Should().Be(evidencia.FechaVencimiento);
                var huellaOriginal = await HuellaAsync(almacen, original.ArchivoUrl!);
                huellaOriginal.Should().Be(evidencia.HuellaSha256, "la huella registrada es la del PDF original");
                huellasCopia[evidencia.Id].Should().Be(huellaOriginal, "la copia del Tenant TCE es el PDF del original");
                tiposTec[original.TipoDocumentoId].Should().Be(tiposTce[evidencia.TipoDocumentoId], "el original es del mismo requisito");
            }
        }

        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var tipos = await db.TiposDocumento.ToDictionaryAsync(t => t.Id, t => t.Nombre);
            var alturaJavier = evidencias.Single(e => tipos[e.TipoDocumentoId] == InboundDemoSeeder.TipoTrabajosEnAltura && e.SujetoNombre == "Javier Lasheras Pina");
            alturaJavier.FechaVencimiento.Should().BeBefore(diaDemostracion.AddDays(-InboundDemoSeeder.ToleranciaDias),
                "el día de la demostración, la de Javier está vencida fuera de cualquier tolerancia: rojo");
            var seguridadSocial = evidencias.Single(e => tipos[e.TipoDocumentoId] == "Certificado de estar al corriente con la Seguridad Social");
            seguridadSocial.TrabajadorOrigenId.Should().BeNull();
            // La ventana de ámbar de EvaluadorAptitudInbound.Valorar: vencida (día > vencimiento) y dentro de la tolerancia
            // (día <= vencimiento + tolerancia). El requisito del lote es «Fija 1 mes» (InboundDemoSeeder), así que el vencimiento
            // que evalúa VencimientoDe es el más temprano entre la emisión + 1 mes y el del documento: los dos caen en la ventana,
            // y con ellos el más temprano, sea cual sea la longitud del mes. No ejecuta el evaluador: mide las fechas que lee.
            seguridadSocial.FechaVencimiento.Should().NotBeNull();
            foreach (var (vencimiento, cual) in new[]
                     {
                         (seguridadSocial.FechaVencimiento!.Value, "el vencimiento del documento"),
                         (seguridadSocial.FechaEmision.AddMonths(1), "la emisión más la vigencia fija de 1 mes"),
                     })
            {
                vencimiento.Should().BeBefore(diaDemostracion,
                    $"el original no se corrige: el día de la demostración ya ha vencido ({cual})");
                vencimiento.Should().BeOnOrAfter(diaDemostracion.AddDays(-InboundDemoSeeder.ToleranciaDias),
                    $"y sigue dentro de la tolerancia del requisito: Laura da ámbar, no rojo ({cual})");
            }

            var credenciales = await db.CredencialesAcceso.ToListAsync();
            credenciales.Select(c => c.SujetoNombre).Should().BeEquivalentTo(["Laura Gimeno Royo", "Javier Lasheras Pina"]);
            credenciales.Should().OnlyContain(c => c.Estado == EstadoCredencialAcceso.Emitida && c.Serie == 1);
        }
    }

    /// <summary>
    /// Como en el producto desde B-09a2, la procedencia de cada evidencia lleva como <c>AutorizacionId</c> el id del propio
    /// contrato (deuda de nombre declarada en <c>app_inbound_lectura_del_contrato</c>), no el de ninguna autorización M1.
    /// </summary>
    [Fact]
    public async Task La_procedencia_de_cada_evidencia_lleva_el_contrato_como_AutorizacionId()
    {
        var tceId = await Arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
        var procedencias = await Arnes.EnTenantAsync(tceId, (db, _) => db.EvidenciasInbound
            .Where(e => e.Estado == EstadoEvidenciaInbound.Aceptada)
            .Select(e => new { e.ContratoAccesoId, e.AutorizacionId })
            .ToListAsync());

        procedencias.Should().HaveCount(6, "control positivo: el modo añade las seis evidencias del recorrido");
        procedencias.Should().OnlyContain(p => p.AutorizacionId == p.ContratoAccesoId && p.AutorizacionId != Guid.Empty);
    }

    [Fact]
    public async Task Con_otro_dominio_se_niega_antes_de_escribir()
    {
        var antes = await Instantanea.TomarAsync(Arnes);

        var emitir = () => CredencialesDemoInboundAdministrativaFixture.EmitirEnAsync(
            Arnes, CredencialesDemoInboundAdministrativaFixture.Opciones(fixture.Directorio, "otro-dominio.es"), NullLogger.Instance);

        await emitir.Should().ThrowAsync<InvalidOperationException>().WithMessage("*InboundCredencialesDemo:DominioCorreo*");
        (await Instantanea.TomarAsync(Arnes)).Should().BeEquivalentTo(antes);
    }

    /// <summary>
    /// La entrada de Program.cs, <see cref="CredencialesDemoInboundAdministrativa.EmitirAsync"/>, valida las precondiciones antes
    /// de tocar la base: con un entorno confirmado que no es el del proceso se niega sin escribir nada ni crear el fichero.
    /// </summary>
    [Fact]
    public async Task La_entrada_del_modo_valida_las_precondiciones_antes_de_escribir()
    {
        var antes = await Instantanea.TomarAsync(Arnes);
        var ficheros = Directory.GetFiles(fixture.Directorio).Length;
        var configuracion = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var opciones = CredencialesDemoInboundAdministrativaFixture.Opciones(fixture.Directorio) with { EntornoConfirmado = "Staging" };

        using var ambito = Arnes.Servicios.CreateScope();
        var emitir = () => CredencialesDemoInboundAdministrativa.EmitirAsync(
            ambito.ServiceProvider, configuracion, new EntornoDePrueba("Production"), opciones, NullLogger.Instance);

        await emitir.Should().ThrowAsync<InvalidOperationException>().WithMessage("*InboundCredencialesDemo:ConfirmarEntorno*");
        (await Instantanea.TomarAsync(Arnes)).Should().BeEquivalentTo(antes);
        Directory.GetFiles(fixture.Directorio).Length.Should().Be(ficheros);
    }
}

/// <summary>
/// Con el lote sembrado pero sin el PDF de los originales en el almacén del Tenant TEC, el modo se niega antes de escribir: ni
/// fichero de credenciales, ni cuenta, ni ninguna otra fila. Arnés propio: borra archivos del lote.
/// </summary>
public class CredencialesDemoInboundAdministrativaSinPdfTests
{
    [Fact]
    public async Task Sin_el_PDF_de_un_original_en_el_almacen_se_niega_antes_de_escribir()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-credenciales-sin-pdf-").FullName;
        try
        {
            var lote = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            lote.Discrepancias.Should().BeEmpty("control positivo: el lote de staging está sembrado entero");

            using (var ambito = arnes.Servicios.CreateScope())
            {
                var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
                var almacen = ambito.ServiceProvider.GetRequiredService<IFileStorageService>();
                var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
                using (AmbitoTenantExplicito.Establecer(tecId))
                {
                    var archivos = await db.Documentos.Where(d => d.ArchivoUrl != null).Select(d => d.ArchivoUrl!).ToListAsync();
                    archivos.Should().NotBeEmpty("control positivo: el lote siembra los PDF de los originales");
                    foreach (var archivo in archivos)
                        await almacen.EliminarAsync(archivo);
                }
            }

            var antes = await Instantanea.TomarAsync(arnes);
            var ficheros = Directory.GetFiles(directorio).Length;

            var emitir = () => CredencialesDemoInboundAdministrativaFixture.EmitirEnAsync(
                arnes, CredencialesDemoInboundAdministrativaFixture.Opciones(directorio), NullLogger.Instance);

            await emitir.Should().ThrowAsync<FileNotFoundException>();
            (await Instantanea.TomarAsync(arnes)).Should().BeEquivalentTo(antes, "ninguna cuenta, asignación, evidencia ni credencial");
            Directory.GetFiles(directorio).Length.Should().Be(ficheros, "el fichero de credenciales no llega a crearse");
            arnes.Correo.Intentos.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }
}

/// <summary>Sin el lote de staging sembrado, el modo se niega antes de escribir nada.</summary>
public class CredencialesDemoInboundAdministrativaSinLoteTests
{
    [Fact]
    public async Task Sin_los_Tenants_del_lote_con_su_marcador_se_niega_y_no_crea_el_fichero()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-credenciales-sin-lote-").FullName;
        try
        {
            var emitir = () => CredencialesDemoInboundAdministrativaFixture.EmitirEnAsync(
                arnes, CredencialesDemoInboundAdministrativaFixture.Opciones(directorio), NullLogger.Instance);

            await emitir.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no está sembrado entero*--sembrar-demo-inbound*");
            Directory.GetFiles(directorio).Should().BeEmpty();
            arnes.Correo.Intentos.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }
}

/// <summary>
/// Sin una de las piezas que el producto exige para que el Tenant TCE lea los documentos del Tenant TEC (B-09a2), el modo se
/// niega antes de escribir: ni fichero de credenciales, ni cuenta, ni ninguna otra fila. Una base por caso, porque cada uno
/// quita una pieza del lote, siempre con las entidades y transiciones del dominio, como el Tenant TEC en el producto.
/// </summary>
public class CredencialesDemoInboundAdministrativaSinLecturaTests
{
    public enum PiezaQueFalta
    {
        ConsentimientoRevocado,
        RevocacionSinRestablecer,
        ConfirmacionSustituidaPorRechazo,
        TrabajadorSinAsignacionVigente,
        AsignacionAOtroCentro,
        AsignacionPendiente,
        LineaInboundFinalizada,
    }

    [Theory]
    [InlineData(PiezaQueFalta.ConsentimientoRevocado, "*único consentimiento de lectura sin revocar (medido: 0)*")]
    [InlineData(PiezaQueFalta.RevocacionSinRestablecer, "*revocada, sin restablecer, la lectura del Tenant TCE*")]
    [InlineData(PiezaQueFalta.ConfirmacionSustituidaPorRechazo, "*confirmación vigente del Tenant TCE en estado Confirmado*")]
    [InlineData(PiezaQueFalta.TrabajadorSinAsignacionVigente, "*no tiene una asignación vigente y Confirmada al contrato*")]
    [InlineData(PiezaQueFalta.AsignacionAOtroCentro, "*no tiene una asignación vigente y Confirmada al contrato y a su Centro*")]
    [InlineData(PiezaQueFalta.AsignacionPendiente, "*no tiene una asignación vigente y Confirmada al contrato y a su Centro*")]
    [InlineData(PiezaQueFalta.LineaInboundFinalizada, "*no tiene la línea Inbound vigente*")]
    public async Task Sin_una_pieza_de_la_lectura_del_producto_se_niega_antes_de_escribir(PiezaQueFalta pieza, string mensaje)
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-credenciales-sin-lectura-").FullName;
        try
        {
            var lote = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            lote.Discrepancias.Should().BeEmpty("control positivo: el lote de staging está sembrado entero");
            var tceId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            var tecId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantMoncayo);
            var emailUsuarioTec = InboundDemoAdministrativa.CuentasDe(InboundDemoAdministrativaFixture.Dominio).UsuarioMoncayo;

            // Del Tenant TCE: el contrato Activo con Montajes Moncayo, su Centro actual y otro Centro del Tenant TCE.
            var (contratoId, centroContrato, otroCentro) = await arnes.EnTenantAsync(tceId, async (db, _) =>
            {
                var contrato = await db.ContratosAcceso
                    .Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo && c.TenantContratistaId == tecId)
                    .Select(c => new { c.Id, c.CentroId })
                    .SingleAsync();
                var otro = await db.Centros.Where(c => c.Id != contrato.CentroId).Select(c => c.Id).FirstAsync();
                return (contrato.Id, contrato.CentroId, otro);
            });
            otroCentro.Should().NotBe(centroContrato, "control: el Tenant TCE tiene otro Centro");

            // La línea Inbound es del plano comercial: la finaliza la plataforma (DarDeBajaLineaInboundCommand), aquí con el
            // contexto de bootstrap y la transición del dominio. El interceptor de sellado rechaza modificar una fila de otro
            // Tenant que el de ITenantActual, y el contexto de bootstrap no tiene sesión: la escritura va en el ámbito explícito
            // del Tenant TCE, que es el propietario de la línea (como SembrarLoteInboundAsync al contratarla).
            var escritasTce = pieza != PiezaQueFalta.LineaInboundFinalizada ? 0 : await arnes.ComoBootstrapAsync(async b =>
            {
                using (AmbitoTenantExplicito.Establecer(tceId))
                {
                    var linea = await b.ProductosContratados.IgnoreQueryFilters().SingleAsync(
                        p => p.TenantId == tceId && p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente);
                    var ahora = DateTime.UtcNow;
                    linea.Finalizar(ahora, ahora);
                    return await b.SaveChangesAsync();
                }
            });

            var escritas = escritasTce + await arnes.EnTenantAsync(tecId, async (db, _) =>
            {
                var usuarioTec = await db.Users.Where(u => u.Email == emailUsuarioTec).Select(u => u.Id).SingleAsync();
                var ahora = DateTime.UtcNow;
                switch (pieza)
                {
                    case PiezaQueFalta.ConsentimientoRevocado:
                        (await db.ConsentimientosLecturaDocumental.SingleAsync(c => c.RevocadoEnUtc == null)).Revocar(usuarioTec, ahora);
                        break;
                    case PiezaQueFalta.RevocacionSinRestablecer:
                        db.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(tceId, usuarioTec, ahora));
                        break;
                    case PiezaQueFalta.ConfirmacionSustituidaPorRechazo:
                        // Como DecidirTenantTce: la vigente queda sustituida y la nueva, Rechazado, va en un segundo guardado.
                        var vigente = await db.ConfirmacionesTenantTce.SingleAsync(c => c.TenantTceId == tceId && c.SustituidaEnUtc == null);
                        var rechazo = vigente.CambiarDecision(usuarioTec, ahora);
                        await db.SaveChangesAsync();
                        db.ConfirmacionesTenantTce.Add(rechazo);
                        break;
                    case PiezaQueFalta.TrabajadorSinAsignacionVigente:
                        // Laura es del recorrido y está asignada al contrato Activo: sin esa asignación, el producto no deja leer sus documentos.
                        var laura = await db.Trabajadores.Where(t => t.Nombre == "Laura" && t.Apellidos == "Gimeno Royo").Select(t => t.Id).SingleAsync();
                        (await db.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == laura && a.RetiradaEnUtc == null))
                            .Retirar(usuarioTec, ahora);
                        break;
                    case PiezaQueFalta.AsignacionAOtroCentro:
                        // Laura sigue asignada al contrato, pero a otro Centro del Tenant TCE: la lectura exige el Centro actual
                        // del contrato. Primero la retirada y después la asignación nueva, como al reasignar en el producto.
                        var lauraOtroCentro = await db.Trabajadores.Where(t => t.Nombre == "Laura" && t.Apellidos == "Gimeno Royo").Select(t => t.Id).SingleAsync();
                        (await db.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == lauraOtroCentro && a.RetiradaEnUtc == null))
                            .Retirar(usuarioTec, ahora);
                        await db.SaveChangesAsync();
                        db.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                            tceId, contratoId, otroCentro, lauraOtroCentro, usuarioTec, ahora));
                        break;
                    case PiezaQueFalta.AsignacionPendiente:
                        // Laura vuelve a quedar asignada al contrato y a su Centro actual, pero la asignación nueva nace
                        // pendiente de confirmar por el Tenant TCE (D3): sin Confirmada, el producto no deja leer sus
                        // documentos (C4), y el modo no puede copiarlos.
                        var lauraPendiente = await db.Trabajadores.Where(t => t.Nombre == "Laura" && t.Apellidos == "Gimeno Royo").Select(t => t.Id).SingleAsync();
                        var confirmada = await db.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == lauraPendiente && a.RetiradaEnUtc == null);
                        confirmada.Estado.Should().Be(EstadoAsignacionTrabajadorContrato.Confirmada, "control positivo: la siembra la dejó Confirmada");
                        confirmada.Retirar(usuarioTec, ahora);
                        await db.SaveChangesAsync();
                        db.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                            tceId, contratoId, centroContrato, lauraPendiente, usuarioTec, ahora));
                        break;
                }
                return await db.SaveChangesAsync();
            });
            escritas.Should().BeGreaterThan(0, "control positivo: el caso quita de verdad su pieza");

            var antes = await Instantanea.TomarAsync(arnes);
            var ficheros = Directory.GetFiles(directorio).Length;

            var emitir = () => CredencialesDemoInboundAdministrativaFixture.EmitirEnAsync(
                arnes, CredencialesDemoInboundAdministrativaFixture.Opciones(directorio), NullLogger.Instance);

            await emitir.Should().ThrowAsync<InvalidOperationException>().WithMessage(mensaje);
            (await Instantanea.TomarAsync(arnes)).Should().BeEquivalentTo(antes, "ninguna cuenta, asignación, evidencia ni credencial");
            Directory.GetFiles(directorio).Length.Should().Be(ficheros, "el fichero de credenciales no llega a crearse");
            arnes.Correo.Intentos.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }
}

/// <summary>
/// Un Tenant TEC del lote sembrado antes de B-09a2 (#126) tiene autorizaciones de lectura del modelo M1 y no tiene el
/// consentimiento único: la siembra lo trata como datos de otra versión, pide retirar los Tenants de demo y volver a sembrar,
/// y no retira nada. Se reproduce en Electricidad Ribera Baja, a la que esta versión no da consentimiento, con la autorización
/// M1 que concedía la siembra anterior (la tabla sigue admitiendo filas hasta su retirada, B9-4).
/// </summary>
public class InboundDemoAdministrativaLecturaM1Tests
{
    [Fact]
    public async Task Un_Tenant_TEC_con_autorizaciones_M1_y_sin_consentimiento_se_rechaza_como_otra_version_sin_retirar_nada()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-lectura-m1-").FullName;
        try
        {
            var lote = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            lote.Discrepancias.Should().BeEmpty("control positivo: el lote de staging está sembrado entero");
            var tceId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            var riberaId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantRibera);
            var contratoId = await arnes.EnTenantAsync(tceId, (db, _) =>
                db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.RiberaSuspendido).Select(c => c.Id).SingleAsync());
            var emailUsuarioTec = InboundDemoAdministrativa.CuentasDe(InboundDemoAdministrativaFixture.Dominio).UsuarioRibera;

            await arnes.EnTenantAsync(riberaId, async (db, _) =>
            {
                (await db.ConsentimientosLecturaDocumental.AnyAsync()).Should().BeFalse("control: esta versión no da consentimiento a Ribera");
                var usuarioTec = await db.Users.Where(u => u.Email == emailUsuarioTec).Select(u => u.Id).SingleAsync();
                db.AutorizacionesLecturaDocumental.Add(AutorizacionLecturaDocumental.Conceder(
                    tceId, contratoId, incluyeDocumentosEmpresa: true, DiaDeNegocio.Hoy().AddDays(-30), vigenciaHasta: null,
                    usuarioTec, DateTime.UtcNow));
                return await db.SaveChangesAsync();
            });

            var sembrar = () => InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);

            (await sembrar.Should().ThrowAsync<InvalidOperationException>().WithMessage(
                $"*«{InboundDemoSeeder.NombreTenantRibera}»*otra versión*modelo M1*--retirar-tenant-demo*volver a sembrar*"))
                .Which.Message.Should().NotContain(InboundDemoSeeder.NombreTenantMoncayo,
                    "Montajes Moncayo tiene el consentimiento único: es de esta versión");
            (await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantRibera)).Should().Be(riberaId, "la guarda no retira nada");
            (await arnes.EnTenantAsync(riberaId, (db, _) => db.AutorizacionesLecturaDocumental.CountAsync()))
                .Should().Be(1, "ni borra la autorización M1");
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }

    /// <summary>
    /// Una base sembrada antes de retirar M1 de la siembra conserva en Montajes Moncayo las autorizaciones M1 que la siembra
    /// le concedía, junto al consentimiento único. Volver a sembrar no las borra ni las cuenta como discrepancia: la siembra
    /// ya no las crea, pero tampoco exige que no existan.
    /// </summary>
    [Fact]
    public async Task Una_base_ya_sembrada_con_autorizaciones_M1_y_consentimiento_se_vuelve_a_sembrar_sin_discrepancias()
    {
        await using var arnes = await ArnesPilotoOutbound.CrearAsync();
        var directorio = Directory.CreateTempSubdirectory("inbound-demo-m1-heredada-").FullName;
        try
        {
            var lote = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);
            lote.Discrepancias.Should().BeEmpty("control positivo: el lote de staging está sembrado entero");
            var tceId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantTce);
            var moncayoId = await arnes.TenantIdAsync(InboundDemoSeeder.NombreTenantMoncayo);
            var contratoId = await arnes.EnTenantAsync(tceId, (db, _) =>
                db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo).Select(c => c.Id).SingleAsync());
            var emailUsuarioTec = InboundDemoAdministrativa.CuentasDe(InboundDemoAdministrativaFixture.Dominio).UsuarioMoncayo;

            await arnes.EnTenantAsync(moncayoId, async (db, _) =>
            {
                (await db.ConsentimientosLecturaDocumental.AnyAsync()).Should().BeTrue("control: Montajes Moncayo consiente la lectura");
                (await db.AutorizacionesLecturaDocumental.AnyAsync()).Should().BeFalse("control: la siembra ya no concede M1");
                var usuarioTec = await db.Users.Where(u => u.Email == emailUsuarioTec).Select(u => u.Id).SingleAsync();
                db.AutorizacionesLecturaDocumental.Add(AutorizacionLecturaDocumental.Conceder(
                    tceId, contratoId, incluyeDocumentosEmpresa: true, DiaDeNegocio.Hoy().AddDays(-120), vigenciaHasta: null,
                    usuarioTec, DateTime.UtcNow));
                return await db.SaveChangesAsync();
            });

            var segunda = await InboundDemoAdministrativaFixture.SembrarEnAsync(
                arnes, InboundDemoAdministrativaFixture.Opciones(directorio), NullLogger.Instance);

            segunda.Discrepancias.Should().BeEmpty("una M1 heredada de una siembra anterior no es una discrepancia");
            (await arnes.EnTenantAsync(moncayoId, (db, _) => db.AutorizacionesLecturaDocumental.CountAsync()))
                .Should().Be(1, "la siembra no borra la autorización M1 heredada");
        }
        finally
        {
            Directory.Delete(directorio, recursive: true);
        }
    }
}
