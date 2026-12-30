using CaeManager.Domain.ApiKeys;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Exportacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Qué columnas y qué tablas entran en la exportación completa de un Tenant propietario, medido
/// sobre el modelo real de <see cref="CaeManagerDbContext"/> (sin conexión). Lo que no entra es tan
/// importante como lo que entra: ninguna columna cifrada en reposo, ningún hash de clave de API y
/// ninguna tabla sin Tenant (catálogos globales, asignaciones entre Tenants, plano de plataforma).
/// </summary>
public class ExportacionCompletaTenantTests
{
    private static readonly IModel Modelo = CrearContextoSinConexion().Model;

    [Fact]
    public void Ninguna_columna_cifrada_en_reposo_se_exporta()
    {
        var cifradas = Modelo.GetEntityTypes()
            .SelectMany(t => t.GetProperties())
            .Where(p => p.GetValueConverter() is { } c && c.ModelClrType == typeof(string) && c.ProviderClrType == typeof(string))
            .ToList();

        cifradas.Should().NotBeEmpty("guarda del instrumento: el modelo cifra credenciales con conversores de texto a texto");
        cifradas.Should().OnlyContain(p => ExportacionCompletaTenant.EsSecreta(p));
    }

    [Theory]
    [InlineData(typeof(CredencialAccesoEmpresa), "Contrasena")]
    [InlineData(typeof(CredencialAccesoEmpresa), "Usuario")]
    [InlineData(typeof(CredencialAccesoSubcontrata), "Contrasena")]
    [InlineData(typeof(AccesoPlataformaCaeEmpresa), "Contrasena")]
    [InlineData(typeof(CanalGestionDocumental), "Contrasena")]
    [InlineData(typeof(CredencialIntegracion), "RefreshToken")]
    [InlineData(typeof(CredencialIntegracion), "AccessToken")]
    [InlineData(typeof(CredencialConexionPlataformaCae), "SecretoApi")]
    [InlineData(typeof(SuscripcionWebhook), "ClientState")]
    [InlineData(typeof(LineaWhatsApp), "TokenAcceso")]
    [InlineData(typeof(EventoWebhook), "PayloadCrudo")]
    [InlineData(typeof(ClaveApi), "HashClave")]
    [InlineData(typeof(ClaveIntegracionTenant), "HashClave")]
    [InlineData(typeof(CaeManager.Domain.Exportacion.SolicitudExportacionCompleta), "ContrasenaProtegida")]
    public void Los_secretos_conocidos_no_se_exportan(Type entidad, string propiedad)
    {
        var columna = Modelo.FindEntityType(entidad)!.FindProperty(propiedad);

        columna.Should().NotBeNull($"{entidad.Name}.{propiedad} tiene que seguir existiendo para que esta prueba mida algo");
        ExportacionCompletaTenant.EsSecreta(columna!).Should().BeTrue();
    }

    /// <summary>Los alcances de la clave salen con su nombre: solo es secreta la huella de la propia clave.</summary>
    [Fact]
    public void Los_alcances_de_la_clave_de_integracion_se_exportan()
    {
        var columna = Modelo.FindEntityType(typeof(ClaveIntegracionTenant))!.FindProperty("AlcancesConcedidos");

        columna.Should().NotBeNull();
        columna!.PropertyInfo.Should().NotBeNull();
        ExportacionCompletaTenant.EsSecreta(columna).Should().BeFalse();
    }

    /// <summary>
    /// Las colecciones que el dominio expone de solo lectura se guardan en un campo privado: no tienen propiedad en el
    /// modelo y salen con el nombre de su columna. Lo que no sale tiene que ser un secreto o una columna de EF sin dato propio.
    /// </summary>
    [Fact]
    public void Ninguna_columna_con_dato_se_queda_fuera_sin_ser_un_secreto()
    {
        var tipos = ExportacionCompletaTenant.TiposExportables(Modelo).SelectMany(t => t.GetDerivedTypesInclusive())
            .SelectMany(ConSusPropios).ToList();
        var fuera = tipos.SelectMany(t => t.GetProperties()
                .Where(p => !ExportacionCompletaTenant.EsSecreta(p) && !ExportacionCompletaTenant.ColumnasExportables(t).Contains(p)))
            .Select(p => $"{p.DeclaringType.ClrType.Name}.{p.Name}").Distinct().Order().ToList();

        // Marca de un solo guardado (ConcurrenciaOptimistaInterceptor): no dice nada del Documento.
        fuera.Should().Equal("Documento.ComprobarCondicionesInbound");

        // Congelada a propósito, como la de la cuenta: un campo privado nuevo no sale sin que alguien decida aquí que puede.
        tipos.SelectMany(ExportacionCompletaTenant.ColumnasExportables).Where(p => p.PropertyInfo is null)
            .Select(p => $"{p.DeclaringType.ClrType.Name}.{ExportacionCompletaTenant.NombreExportado(p)}").Distinct().Order()
            .Should().Equal("EnvioReclamacion.Entregados", "EnvioReclamacion.EntregadosEnCopia", "PlantillaCredencial.CamposOpcionales",
                "PoliticaPaisesInicioSesion.PaisesPermitidos", "RequisitoPlantilla.Equivalencias");

        static IEnumerable<IEntityType> ConSusPropios(IEntityType tipo) =>
            [tipo, .. tipo.GetNavigations().Where(n => n.TargetEntityType.IsOwned() && !n.IsOnDependent).SelectMany(n => ConSusPropios(n.TargetEntityType))];
    }

    [Fact]
    public void La_revalidacion_de_identidad_exporta_solo_los_Clientes_empresariales_con_el_ajuste_activo()
    {
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        var activo = Guid.NewGuid();
        var inactivo = Guid.NewGuid();
        var usuario = Guid.NewGuid();
        var ahora = DateTime.UtcNow;
        configuracion.CambiarRevalidacionIdentidad(activo, true, usuario, ahora);
        configuracion.CambiarRevalidacionIdentidad(inactivo, true, usuario, ahora);
        configuracion.CambiarRevalidacionIdentidad(inactivo, false, usuario, ahora);

        var tipo = ExportacionCompletaTenant.TiposExportables(Modelo).Single(t => t.ClrType == configuracion.GetType());
        var columna = ExportacionCompletaTenant.ColumnasExportables(tipo)
            .Single(p => ExportacionCompletaTenant.NombreExportado(p) == "RevalidacionIdentidad");
        columna.PropertyInfo.Should().NotBeNull();
        var exportados = ExportacionCompletaTenant.ValorExportado(columna, configuracion).Should().BeOfType<Guid[]>().Which;
        exportados.Should().Equal(activo);
        exportados[0] = inactivo;
        configuracion.RevalidaAlCambiarIdentidad(activo).Should().BeTrue();
        configuracion.RevalidaAlCambiarIdentidad(inactivo).Should().BeFalse();
    }

    [Fact]
    public void Las_direcciones_entregadas_de_una_reclamacion_se_exportan_con_su_valor()
    {
        var envio = CaeManager.Domain.Reclamaciones.EnvioReclamacion.Iniciar(
            Guid.NewGuid(), new string('a', CaeManager.Domain.Reclamaciones.EnvioReclamacion.LongitudHuella), DateTime.UtcNow);
        envio.FijarContenidoInicial(new("Asunto", "Cuerpo", CaeManager.Domain.Common.IdiomaPreferido.Espanol));
        envio.RegistrarEntrega("directo@example.com", enCopia: false);
        envio.RegistrarEntrega("copia@example.com", enCopia: true);

        var valores = ExportacionCompletaTenant.ColumnasExportables(Modelo.FindEntityType(envio.GetType())!)
            .ToDictionary(ExportacionCompletaTenant.NombreExportado, p => ExportacionCompletaTenant.ValorExportado(p, envio));

        valores.Should().NotContainKey("ContenidoInicialProtegido").And.NotContainKey("ContenidoInicial");
        valores["Entregados"].Should().BeEquivalentTo(new[] { "directo@example.com" });
        valores["EntregadosEnCopia"].Should().BeEquivalentTo(new[] { "copia@example.com" });
    }

    [Fact]
    public void Solo_se_exportan_tablas_con_Tenant_y_estan_las_del_dominio_CAE()
    {
        var tipos = ExportacionCompletaTenant.TiposExportables(Modelo).Select(t => t.ClrType).ToList();

        tipos.Should().OnlyContain(t => typeof(EntidadConTenant).IsAssignableFrom(t));
        tipos.Select(t => t.Name).Should().Contain(
            ["Empresa", "Trabajador", "Vehiculo", "Centro", "Documento", "Proyecto", "Visita", "Incidencia",
             "Conversacion", "Mensaje", "RegistroAuditoria", "CredencialAcceso", "RegistroAcceso"]);
        tipos.Select(t => t.Name).Should().NotContain(
            ["Tenant", "AsignacionOperacion", "AsignacionCartera", "ConcesionPrivilegio", "SesionPrivilegiada", "DelegacionTenant",
             "TareaAsistente", "TurnoTareaAsistente", "PasoTareaAsistente"]);
        tipos.Should().OnlyHaveUniqueItems();
    }

    /// <summary>
    /// La actividad de Soporte TALVEG es registro de seguridad de TALVEG (decisión de Legal y cumplimiento, 2026-11-17):
    /// la RLS de lectura solo la abre al Administrador del Tenant y a la plataforma de la visita, y la exportación corre
    /// sin sesión de usuario. Si siguiera en el recorrido saldría su fichero vacío y diría «no hay actividad».
    /// </summary>
    [Fact]
    public void La_actividad_de_Soporte_no_se_exporta_ni_como_fichero_vacio_y_el_manifiesto_la_declara_con_su_motivo()
    {
        var tabla = Modelo.FindEntityType(typeof(CaeManager.Domain.Soporte.RegistroActividadSoporte));
        tabla.Should().NotBeNull("guarda del instrumento: la entidad sigue en el modelo y es una entidad con Tenant");
        typeof(EntidadConTenant).IsAssignableFrom(tabla!.ClrType).Should().BeTrue(
            "sin la exclusión explícita, TiposExportables la recorrería");

        ExportacionCompletaTenant.TiposExportables(Modelo).Select(t => t.ClrType.Name)
            .Should().NotContain("RegistroActividadSoporte", "no se genera datos/RegistroActividadSoporte.json");

        ExportacionCompletaTenant.NoIncluidoDeclarado.Should().ContainKey(
            ExportacionCompletaTenant.NoIncluidoActividadSoporte, "el manifiesto la declara, no la calla");
        ExportacionCompletaTenant.NoIncluidoDeclarado[ExportacionCompletaTenant.NoIncluidoActividadSoporte].Should().Be(
            "registro de seguridad del que TALVEG es responsable; disponible a petición como información de cumplimiento (DPA § 10.1, art. 28.3.h RGPD)");
    }

    /// <summary>
    /// Congelada a propósito: una columna nueva en la cuenta (un secreto, un token) no entra en la
    /// exportación sin que alguien decida aquí que puede salir.
    /// </summary>
    [Fact]
    public void Las_columnas_exportadas_de_la_cuenta_son_exactamente_las_de_perfil()
    {
        var columnas = ExportacionCompletaTenant.ColumnasExportablesDeUsuario(
            Modelo.FindEntityType(typeof(CaeManager.Infrastructure.Identity.ApplicationUser))!).Select(p => p.Name);

        columnas.Should().BeEquivalentTo(
            "Id", "TenantId", "UserName", "Email", "EmailConfirmed", "PhoneNumber", "PhoneNumberConfirmed",
            "TwoFactorEnabled", "LockoutEnd", "LockoutEnabled", "AccessFailedCount", "NombreCompleto", "Tema", "Idioma",
            "Avatar", "CoordinadorUsuarioId", "ClienteId", "DebeCambiarContrasena", "FechaCreacion", "UltimaActividadUtc",
            "PermisoConsultarAccesoDocumentosSensibles", "ClavesApiValidasDesdeUtc", "FechaBajaUtc");
    }

    [Theory]
    [InlineData("almacen/2026/abc.pdf", ".pdf")]
    [InlineData("almacen/abc.PNG", ".png")]
    [InlineData("almacen/abc", "")]
    [InlineData("almacen/abc.p/../x", "")]
    [InlineData("almacen/abc.extensionlarga", "")]
    public void La_extension_del_fichero_exportado_sale_solo_de_una_clave_segura(string clave, string esperada) =>
        ExportacionCompletaTenant.ExtensionSegura(clave).Should().Be(esperada);

    [Fact]
    public void La_lectura_incluye_la_papelera_y_sigue_acotada_al_Tenant_pedido()
    {
        using var contexto = CrearContextoSinConexion();

        var sql = ExportacionCompletaTenant.ConsultaDeTenant<Empresa>(contexto, Guid.NewGuid()).ToQueryString();
        var inicioCondicion = sql.LastIndexOf("WHERE", StringComparison.Ordinal);

        inicioCondicion.Should().BePositive("saltar el filtro global quita también su comparación del Tenant");
        sql[inicioCondicion..].Should().Contain("\"TenantId\"");
        sql[inicioCondicion..].Should().NotContain("EstaEliminado", "las filas de la papelera salen mientras sigan en el servidor");
    }

    [Fact]
    public void El_resultado_no_lleva_la_contrasena_y_la_consola_la_muestra_una_sola_vez()
    {
        typeof(ExportacionCompletaTenant.Resultado).GetProperties().Select(p => p.Name)
            .Should().BeEquivalentTo("TenantId", "NombreTenant", "Recuentos", "DocumentosSinFichero");

        using var salida = new StringWriter();
        ExportacionCompletaTenant.InformarContrasena("contrasena-unica", salida);

        salida.ToString().Split("contrasena-unica").Should().HaveCount(2);
    }

    private static CaeManagerDbContext CrearContextoSinConexion()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = Guid.NewGuid() };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x")
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }
}
