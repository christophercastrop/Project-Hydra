using System.Text.RegularExpressions;
using CaeManager.Application.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Outbound.FileStorage;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Web.Tests;

/// <summary>
/// El recuento de archivos sin dueño (issue #2123) da por suelto lo que ninguna de sus columnas referencia ni la auditoría nombra: una columna
/// olvidada haría pasar por suelto un archivo en uso. Aquí se mira el modelo real de EF; lo que hace contra PostgreSQL, como
/// <c>cae_app_runtime</c>, lo mide la suite de integración.
/// </summary>
public class ColumnasDeArchivoEnElRecuentoTests
{
    private static readonly Regex NombreDeColumnaDeArchivo = new(
        "(Url|Ruta|Clave|Fichero|Archivo|Imagen|Blob|Ubicacion|Adjunto|Pdf|Referencia|Evidencia|Firma|Sello|Logo|Foto|Json|Payload)", RegexOptions.IgnoreCase);

    /// <summary>Columnas de texto cuyo nombre casa y que no guardan una clave del almacén de archivos.</summary>
    private static readonly HashSet<string> NoGuardanUnaClave =
    [
        "AcuseInformacionCentro.FirmanteCargo",
        "AcuseInformacionCentro.FirmanteNombre",
        "AdjuntoMensaje.NombreArchivo",
        "AvisoRevisionNormativa.UrlHtml",
        "CanalGestionDocumental.UrlAcceso",
        "CierreMensualTenantBeneficiario.FotoJson",
        "ClaveApi.HashClave",
        "ClaveIntegracionTenant.HashClave",
        "CobroLiquidacionOperadorCae.ReferenciaFacturaEmisor",
        "CredencialAccesoEmpresa.UrlAcceso",
        "CredencialAccesoSubcontrata.UrlAcceso",
        "DocumentoGenerado.DatosUtilizadosJson",
        "Empresa.CanalFirmaDocumentos",
        "Empresa.FirmanteDocumentos",
        "EventoBandejaSalida.ClaveIdempotencia",
        "EventoBandejaSalida.Payload",
        "EventoRecienteUsuario.UrlDestino",
        "EventoWebhook.PayloadCrudo",
        "ExtraccionIaCache.ExtraccionJson",
        "FiltroGuardado.ValoresJson",
        "FirmaDigitalDocumento.FirmanteNif",
        "FirmaDigitalDocumento.FirmanteNombre",
        "FirmaEnCampoDocumento.FirmanteNombre",
        "FirmaEnCampoDocumento.FirmanteRol",
        "FirmaEnCampoDocumento.HashSha256Pdf",
        "FirmaEnCampoDocumento.Ubicacion",
        "HistorialImportacion.NombreArchivo",
        "IncidenteSeguridadSospechado.Evidencia",
        "IncidenteSeguridadSospechado.SujetoClave",
        "LoteGeneracionDocumento.ContextoJson",
        "MedidaCorrectoraCentro.Evidencia",
        "NotificacionUsuario.UrlAccion",
        "PasoTareaAsistente.AvisosJson",
        "PasoTareaAsistente.CamposPendientesJson",
        "PasoTareaAsistente.DatosJson",
        "PlantillaDocumentoVersion.HashSha256ArchivoOriginal",
        "PlataformaCaeClienteEmpresarial.UrlPortal",
        "RequisitoPlantilla.ReferenciaNormativa",
        "SolicitudCertificacionTgss.EvidenciaNombreArchivo",
        "Subencargado.UbicacionYTransferencia",
        "Tenant.LogoVersion",
        "TipoDocumentoCentro.NombreArchivoOriginal",
        "UsoConexionPlataformaCae.ClaveIdempotencia",
        "VeredictoInbound.SelloAutorSha256", // Huella SHA-256 del sello de seguridad de la sesión de quien decidió.
        "VerificacionExternaSubcontrata.EvidenciaNombreArchivo",
        "VersionInformacionCentro.NombreArchivo"
    ];

    [Fact]
    public void Toda_columna_que_puede_guardar_una_clave_se_mira_o_esta_descartada_a_proposito()
    {
        using var db = CrearContexto(Guid.NewGuid());
        var candidatas = db.Model.GetEntityTypes()
            .Where(t => t.ClrType != typeof(CaeManager.Domain.Archivos.ArchivoPendienteDeReferencia))
            .SelectMany(t => t.GetProperties()
                .Where(p => p.ClrType == typeof(string) && NombreDeColumnaDeArchivo.IsMatch(p.Name))
                .Select(p => $"{t.ClrType.Name}.{p.Name}"))
            .Distinct().ToList();
        var miradas = Campos(db).Select(c => $"{c.Entidad.Name}.{c.Campo}").ToList();

        miradas.Should().OnlyHaveUniqueItems().And.HaveCount(14);
        miradas.Select(m => m.Split('.')[1]).Distinct().Should().BeEquivalentTo(
            ["ArchivoUrl", "ArchivoOriginalUrl", "ImagenUrl", "UbicacionFichero", "LogoArchivoClave", "EvidenciaArchivoRuta"],
            "ClavesDeArchivoSoloPorElChangeTrackerTests busca por estos nombres: uno nuevo se añade también allí");
        miradas.Should().BeSubsetOf(candidatas, "control del patrón: reconoce todas las columnas que ya se miran");
        candidatas.Except(miradas).Should().BeEquivalentTo(NoGuardanUnaClave,
            "una columna nueva que guarde una clave del almacén se añade a RecuentoArchivosSinDueno o a la contribución de su " +
            "módulo; si no la guarda, se descarta aquí");
    }

    [Fact]
    public void Cada_columna_se_consulta_en_su_Tenant_y_tambien_en_las_filas_dadas_de_baja()
    {
        var tenant = Guid.NewGuid();
        using var db = CrearContexto(tenant);
        foreach (var campo in Campos(db))
        {
            var sql = campo.ConsultaEnUso(db, tenant, ["a/b.pdf"]).ToQueryString();

            var columnaTenant = campo.Entidad == typeof(Tenant) ? "Id" : "TenantId";
            sql.Should().Contain($".\"{columnaTenant}\" = @", $"{campo.Entidad.Name} se acota al Tenant propietario");
            sql.Should().Contain($".\"{campo.Campo}\" = ANY", $"{campo.Entidad.Name} se busca por su columna");
            sql.Should().NotContain("EstaEliminado", "una fila dada de baja se puede restaurar y conserva su archivo");
        }
    }

    [Fact]
    public void El_plazo_se_mide_con_el_reloj_de_la_base()
    {
        var tenant = Guid.NewGuid();
        using var db = CrearContexto(tenant);

        var sql = RecuentoArchivosSinDueno.PaginaDeClaves(db, tenant, "a", 10).ToQueryString();

        sql.Should().MatchRegex("\"GuardadoEnUtc\" < now\\(\\) - ").And.Contain("ORDER BY").And.Contain("LIMIT");
        RecuentoArchivosSinDueno.Plazo.Should().Be(TimeSpan.FromHours(24));
    }

    [Fact]
    public void La_auditoria_se_pide_por_paginas_del_Tenant_y_sin_traer_el_contenido_que_no_nombra_su_carpeta()
    {
        var tenant = Guid.NewGuid();
        using var db = CrearContexto(tenant);

        var sql = RecuentoArchivosSinDueno.PaginaDeAuditoria(db, tenant, $"{tenant:N}/", (DateTime.UtcNow, Guid.NewGuid()), 10).ToQueryString();

        sql.Should().Contain(".\"TenantId\" = @").And.Contain("ORDER BY").And.Contain("LIMIT").And.Contain(".\"FechaUtc\" >= @");
        foreach (var lado in new[] { "DatosAntes", "DatosDespues" })
            sql.Should().MatchRegex($"CASE\\s+WHEN [^\\n]*\"{lado}\" LIKE [^\\n]*THEN [^\\n]*\"{lado}\"\\s+END");
    }

    [Theory]
    [InlineData("""{"ArchivoUrl":"t/abc123.pdf"}""", true)]
    [InlineData("""{"ArchivoUrl":"t/abc123"}""", true)]
    [InlineData("""{"Texto":"t/abc123, sustituido"}""", true)]
    [InlineData("""{"Texto":"{\"ArchivoUrl\":\"t/abc123\"}"}""", true)]
    [InlineData("""{"Uno":"t/otro.pdf","Dos":"t/abc123.pdf"}""", true)]
    [InlineData("""{"ArchivoUrl":"t/abc1234.pdf"}""", false)]
    [InlineData("""{"ArchivoUrl":"u/abc123.pdf"}""", false)]
    [InlineData(null, false)]
    public void Un_archivo_consta_en_la_auditoria_si_su_nombre_sigue_a_la_carpeta_del_Tenant(string? json, bool consta)
    {
        var encontrados = new HashSet<string>();
        RecuentoArchivosSinDueno.AnotarNombradas(json, "t/", ["abc123"], encontrados);
        encontrados.Should().HaveCount(consta ? 1 : 0);
    }

    [Fact]
    public async Task Sin_el_ambito_de_su_Tenant_no_cuenta()
    {
        var tenant = Guid.NewGuid();
        await using var db = CrearContexto(tenant);
        var recuento = Crear(db);

        await FluentActions.Awaiting(() => recuento.ContarAsync(tenant, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*exige el ámbito*");
        using (AmbitoTenantExplicito.Establecer(Guid.NewGuid()))
            await FluentActions.Awaiting(() => recuento.ContarAsync(tenant, CancellationToken.None))
                .Should().ThrowAsync<InvalidOperationException>().WithMessage("*exige el ámbito*");
    }

    [Fact]
    public void Sin_la_contribucion_de_un_modulo_declarado_el_recuento_no_se_crea()
    {
        using var db = CrearContexto(Guid.NewGuid());
        using var servicios = new ServiceCollection()
            .AddSingleton(new ModulosConReferenciasArchivo([ReferenciasArchivoInbound.NombreDelModulo])).BuildServiceProvider();

        var crear = () => new RecuentoArchivosSinDueno(db, new SinAlmacen(), Options.Create(new RecuentoArchivosSinDuenoOptions()), servicios);

        crear.Should().Throw<InvalidOperationException>().WithMessage("*Inbound*el recuento no se ejecuta*");
    }

    [Fact]
    public async Task Apagado_de_serie_no_pide_el_liderazgo()
    {
        var liderazgo = new LiderQueCuenta();
        using var servicio = new RecuentoArchivosSinDuenoHostedService(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), liderazgo,
            Options.Create(new RecuentoArchivosSinDuenoOptions()), NullLogger<RecuentoArchivosSinDuenoHostedService>.Instance);

        await servicio.StartAsync(CancellationToken.None);
        await servicio.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(20));

        liderazgo.Veces.Should().Be(0);
    }

    [Fact]
    public async Task Encendido_cuenta_al_arrancar_como_lider_y_un_fallo_no_lo_tumba()
    {
        var liderazgo = new LiderQueCuenta();
        using var servicio = new RecuentoArchivosSinDuenoHostedService(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), liderazgo,
            Options.Create(new RecuentoArchivosSinDuenoOptions { Activo = true }), NullLogger<RecuentoArchivosSinDuenoHostedService>.Instance);

        await servicio.StartAsync(CancellationToken.None);
        await liderazgo.Llamado.Task.WaitAsync(TimeSpan.FromSeconds(20));
        servicio.ExecuteTask!.IsCompleted.Should().BeFalse("espera a la próxima pasada");
        await servicio.StopAsync(CancellationToken.None);

        liderazgo.Veces.Should().Be(1);
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(3600, 3600)]
    [InlineData(60 * 86400, 7 * 86400)]
    public void El_intervalo_queda_entre_un_minuto_y_siete_dias(int segundos, int esperados) =>
        RecuentoArchivosSinDuenoHostedService.IntervaloEfectivo(new() { Intervalo = TimeSpan.FromSeconds(segundos) })
            .Should().Be(TimeSpan.FromSeconds(esperados));

    private static IReadOnlyList<CampoReferenciaArchivo> Campos(CaeManagerDbContext db)
    {
        var campos = Crear(db).Campos;
        campos.Select(c => (c.Entidad, c.Campo)).Should().Contain([
            (typeof(Documento), nameof(Documento.ArchivoUrl)),
            (typeof(VersionInformacionCentro), nameof(VersionInformacionCentro.ArchivoUrl))]);
        return campos;
    }

    private static RecuentoArchivosSinDueno Crear(CaeManagerDbContext db) =>
        new(db, new SinAlmacen(), Options.Create(new RecuentoArchivosSinDuenoOptions()), new ServiceCollection()
            .AddSingleton(new ModulosConReferenciasArchivo([ReferenciasArchivoOutbound.NombreDelModulo, ReferenciasArchivoInbound.NombreDelModulo]))
            .AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoOutbound>()
            .AddSingleton<IContribucionReferenciasArchivo, ReferenciasArchivoInbound>().BuildServiceProvider());

    private static CaeManagerDbContext CrearContexto(Guid tenant) => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql("Host=localhost;Database=no_se_abre;Username=no_se_usa").Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = tenant });

    private sealed class LiderQueCuenta : IEleccionLiderService
    {
        public int Veces { get; private set; }
        public TaskCompletionSource Llamado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            clave.Should().Be("recuento-archivos-sin-dueno");
            Veces++;
            Llamado.TrySetResult();
            throw new InvalidOperationException("fallo de prueba");
        }
    }

    private sealed class SinAlmacen : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
