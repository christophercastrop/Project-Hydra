using System.Text.RegularExpressions;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Primer acceso de la Empresa contratista: lo que una revisión podría romper sin ponerlo en rojo en local. La constancia de
/// continuar sin autorizar no la lee ninguna función de la base, el runtime no la cambia ni la borra, y la autorización única
/// solo se enciende en el Compose de staging. El comportamiento bajo el runtime lo prueba la integración, en CI.
/// </summary>
public class PrimerAccesoAutorizacionUnicaTests
{
    private const string Tabla = "ContinuacionesSinAutorizacion";

    [Fact]
    public void La_constancia_es_del_Tenant_TEC_con_RLS_forzada_y_el_runtime_solo_lee_e_inserta()
    {
        var sql = Regex.Replace(new AnadeContinuacionSinAutorizacion().UpOperations.OfType<SqlOperation>()
            .Should().ContainSingle().Subject.Sql, @"\s+", " ");
        const string t = $"public.\"{Tabla}\"";

        sql.Should().Contain($"ALTER TABLE {t} ENABLE ROW LEVEL SECURITY;")
            .And.Contain($"ALTER TABLE ONLY {t} FORCE ROW LEVEL SECURITY;")
            .And.Contain($"CREATE POLICY aislamiento_tenant ON {t} USING (\"TenantId\" = (SELECT public.app_ctx_tenant_id())) "
                         + "WITH CHECK (\"TenantId\" = (SELECT public.app_ctx_tenant_id()));")
            .And.Contain($"REVOKE ALL ON TABLE {t} FROM PUBLIC, cae_app_runtime, cae_app_soporte, cae_app_aprovisionamiento;");
        Regex.Matches(sql, "CREATE POLICY").Should().ContainSingle();
        Regex.Matches(sql, "GRANT [^;]*;").Select(m => m.Value).Should().Equal(
            $"GRANT SELECT, INSERT ON TABLE {t} TO cae_app_runtime;", $"GRANT SELECT ON TABLE {t} TO cae_app_soporte;");
    }

    [Fact]
    public void Una_respuesta_por_Tenant_y_version()
    {
        var indice = new AnadeContinuacionSinAutorizacion().UpOperations.OfType<CreateIndexOperation>().Should().ContainSingle().Subject;
        indice.IsUnique.Should().BeTrue();
        indice.Filter.Should().BeNull();
        indice.Columns.Should().Equal("TenantId", "VersionTexto");
    }

    [Fact]
    public void Ninguna_otra_migracion_nombra_la_constancia_asi_que_ninguna_funcion_de_lectura_la_consulta()
    {
        // Mutante: contarla como una autorización en app_inbound_tce_tenants_tec_con_lectura o en otra función de lectura.
        var conSql = typeof(AnadeContinuacionSinAutorizacion).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(Migration).IsAssignableFrom(t))
            .Select(t => (t.Name, Sql: ((Migration)Activator.CreateInstance(t)!).UpOperations.OfType<SqlOperation>().Select(o => o.Sql)))
            .ToList();

        conSql.Count(m => m.Sql.Any(s => s.Contains("ConsentimientosLecturaDocumental", StringComparison.Ordinal)))
            .Should().BeGreaterThan(1, "control: el barrido ve las funciones de lectura que consultan el permiso de verdad");
        conSql.Where(m => m.Sql.Any(s => s.Contains(Tabla, StringComparison.Ordinal))).Select(m => m.Name)
            .Should().Equal(nameof(AnadeContinuacionSinAutorizacion));
    }

    [Theory]
    [InlineData("docker-compose.staging.yml", "staging", true)]
    [InlineData("docker-compose.produccion.yml", "produccion", false)]
    public void Cada_Compose_dice_que_despliegue_es_y_solo_staging_la_enciende(string fichero, string despliegue, bool disponible)
    {
        var azul = Servicio(fichero, "app-azul");
        Valor(azul, "Despliegue__Identificador").Should().Be(despliegue);
        Valor(azul, "Inbound__AutorizacionUnica__Habilitada").Should().Be(disponible ? "true" : null);

        // La ranura verde hereda de la azul: no puede llevar su propia copia de las señales.
        var verde = Servicio(fichero, "app-verde");
        verde.Should().Contain(l => l.Contains("service: app-azul", StringComparison.Ordinal));
        verde.Should().NotContain(l => l.Contains("Despliegue__", StringComparison.Ordinal) || l.Contains("AutorizacionUnica", StringComparison.Ordinal));
        Lineas(fichero).Count(l => l.Contains("Despliegue__Identificador", StringComparison.Ordinal)).Should().Be(1);

        // Los nombres del Compose son los que lee el código, y con ellos la app, que arranca como Production, decide lo esperado.
        DisponibilidadAutorizacionUnica.ClaveDespliegue.Replace(":", "__").Should().Be("Despliegue__Identificador");
        DisponibilidadAutorizacionUnica.Clave.Replace(":", "__").Should().Be("Inbound__AutorizacionUnica__Habilitada");
        new DisponibilidadAutorizacionUnica("Production", () => "true", () => Valor(azul, "Despliegue__Identificador"))
            .Disponible.Should().Be(disponible, "aunque la opción llegara copiada al fichero de entorno de producción");
    }

    // Decisión del 2026-12-24: el rótulo del reconocimiento médico en portería se enciende en cada despliegue de staging y sigue
    // apagado en producción hasta que lo revise el DPD.
    [Theory]
    [InlineData("docker-compose.staging.yml", true)]
    [InlineData("docker-compose.produccion.yml", false)]
    public void Solo_el_Compose_de_staging_enciende_el_reconocimiento_medico_en_porteria(string fichero, bool disponible)
    {
        const string variable = "Inbound__PorteriaReconocimientoMedico__Habilitada";
        DisponibilidadReconocimientoMedicoEnPorteria.Clave.Replace(":", "__").Should().Be(variable);

        var azul = Servicio(fichero, "app-azul");
        Valor(azul, variable).Should().Be(disponible ? "true" : null);
        Lineas(fichero).Count(l => l.Contains("PorteriaReconocimientoMedico", StringComparison.OrdinalIgnoreCase))
            .Should().Be(disponible ? 1 : 0, "la ranura verde hereda de la azul y ningún otro servicio la lleva");

        // Un Compose solo toma servicios de otro fichero si lo nombra con `include:` o con `file:` dentro de `extends:`.
        Lineas(fichero).Select(l => l.TrimStart()).Should().NotContain(l =>
            l.StartsWith("include:", StringComparison.Ordinal) || l.StartsWith("file:", StringComparison.Ordinal));

        new DisponibilidadReconocimientoMedicoEnPorteria("Production", () => "true", () => Valor(azul, "Despliegue__Identificador"))
            .Disponible.Should().Be(disponible, "aunque la opción llegara copiada al fichero de entorno de producción");
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData(".env.staging.example")]
    [InlineData("docker-compose.rec196-override.yml")]
    public void Ningun_otro_fichero_de_despliegue_enciende_el_reconocimiento_medico_en_porteria(string fichero) =>
        Lineas(fichero).Should().NotContain(l => l.Contains("PorteriaReconocimientoMedico", StringComparison.OrdinalIgnoreCase));

    // Chris, 2026-12-21 (D1): la validación de documentos de contratistas se enciende en cada despliegue
    // de staging para la beta; producción sigue sin la clave hasta resolver D-12 y B-22.
    [Theory]
    [InlineData("docker-compose.staging.yml", "true")]
    [InlineData("docker-compose.produccion.yml", null)]
    public void Solo_el_Compose_de_staging_enciende_la_validacion_de_contratistas(string fichero, string? esperado)
    {
        Valor(Servicio(fichero, "app-azul"), "Inbound__Validacion__Habilitado").Should().Be(esperado);
        Servicio(fichero, "app-verde").Should().NotContain(l => l.Contains("Inbound__Validacion", StringComparison.Ordinal),
            "la ranura verde hereda de la azul");
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData(".env.staging.example")]
    [InlineData("docker-compose.rec196-override.yml")]
    public void Ninguna_plantilla_de_entorno_enciende_la_validacion_de_contratistas(string fichero) =>
        Lineas(fichero).Should().NotContain(l => l.Contains("Inbound__Validacion__Habilitado", StringComparison.OrdinalIgnoreCase),
            "`.env.example` es la plantilla del `.env` de producción; en staging la pone el Compose");

    [Theory]
    [InlineData(".env.example")]
    [InlineData(".env.staging.example")]
    [InlineData("docker-compose.rec196-override.yml")]
    public void Ningun_otro_fichero_de_despliegue_lleva_las_senales(string fichero) =>
        Lineas(fichero).Should().NotContain(l => l.Contains("Despliegue__Identificador", StringComparison.OrdinalIgnoreCase)
            || l.Contains("AutorizacionUnica", StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void El_marco_monta_una_vez_las_ventanas_de_los_modulos_en_el_circuito_despues_de_las_dos_obligatorias()
    {
        var layout = File.ReadAllText(Path.Combine(Raiz(), "src", "CaeManager.Web", "Components", "Layout", "MainLayout.razor"));
        Regex.Matches(layout, "<ComponentesDeEntrada @rendermode=\"InteractiveServer\"").Should().ContainSingle();
        layout.IndexOf("<ComponentesDeEntrada", StringComparison.Ordinal).Should()
            .BeGreaterThan(layout.IndexOf("AceptacionTerminosGate @rendermode", StringComparison.Ordinal)).And
            .BeGreaterThan(layout.IndexOf("AceptacionContractualGate @rendermode", StringComparison.Ordinal));
    }

    /// <summary>Las líneas sin comentario de un servicio del Compose.</summary>
    private static List<string> Servicio(string fichero, string nombre)
    {
        var bloque = Lineas(fichero).SkipWhile(l => l.TrimEnd() != $"  {nombre}:").Skip(1)
            .TakeWhile(l => l.Length == 0 || l.StartsWith("    ", StringComparison.Ordinal)).ToList();
        bloque.Should().NotBeEmpty($"el servicio {nombre} tiene que estar en {fichero}");
        return bloque;
    }

    private static string? Valor(IEnumerable<string> lineas, string clave) =>
        lineas.Select(l => l.Trim()).SingleOrDefault(l => l.StartsWith(clave + ":", StringComparison.Ordinal))?[(clave.Length + 1)..].Trim().Trim('"');

    private static List<string> Lineas(string fichero) =>
        File.ReadAllLines(Path.Combine(Raiz(), "deploy", "local", fichero)).Where(l => !l.TrimStart().StartsWith('#')).ToList();

    private static string Raiz()
    {
        var actual = new DirectoryInfo(AppContext.BaseDirectory);
        while (actual is not null && !File.Exists(Path.Combine(actual.FullName, "CaeManager.slnx")))
            actual = actual.Parent;
        return actual?.FullName ?? throw new InvalidOperationException("No se encontró CaeManager.slnx.");
    }
}
