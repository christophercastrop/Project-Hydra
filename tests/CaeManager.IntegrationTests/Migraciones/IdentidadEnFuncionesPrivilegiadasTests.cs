using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace CaeManager.IntegrationTests.Migraciones;

/// <summary>
/// Medimos el catálogo resultante, también cuando el SQL se genera con auxiliares o cambia una sobrecarga.
/// Hay funciones históricas de identificación y de mantenimiento que se ejecutan sin usuario. Una función
/// nueva o modificada necesita la guarda de identidad firmada o una revisión explícita de su contrato.
/// </summary>
public class IdentidadEnFuncionesPrivilegiadasTests : IAsyncLifetime
{
    private const string Corte = "20261230100000_AnadeToleranciaMensualDias";
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionDeBaseVacia();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Toda_funcion_privilegiada_nueva_o_modificada_rechaza_la_falta_de_identidad()
    {
        await using var contexto = BaseDatosPostgresDePruebas.ContextoSinConexion();
        contexto.Database.SetConnectionString(_cadena);
        // Una migración nueva intercalada antes del corte tampoco puede entrar en la referencia sin avisar.
        // La huella solo abarca los identificadores históricos, ordenados y separados por LF, sin LF final.
        var anteriores = contexto.Database.GetMigrations().Where(m => string.CompareOrdinal(m, Corte) <= 0).Order(StringComparer.Ordinal);
        var huella = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", anteriores)));
        Convert.ToHexString(huella).Should().Be("9995920A87EDA417DA4605DBFC8737CE9C831429CD2E304941FFEA7849A099C8",
            "intercalar migraciones cambiaría el catálogo de referencia de las funciones privilegiadas");

        var migrador = contexto.GetService<IMigrator>();
        await migrador.MigrateAsync(Corte);
        var antes = await CatalogoAsync();
        antes.Should().Contain(f => f.Cuerpo.Contains("app_ctx_usuario_id()", StringComparison.Ordinal));
        await migrador.MigrateAsync();
        var despues = await CatalogoAsync();
        SinGuarda(antes, despues).Should().BeEmpty(
            "una función SECURITY DEFINER nueva o modificada debe rechazar al usuario sin identidad firmada antes de operar");

        // En esta misma base desechable comprobamos la detección de altas, sobrecargas y sustituciones.
        await contexto.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION public.prueba_identidad() RETURNS int LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF public.app_ctx_usuario_id() IS NULL THEN RAISE EXCEPTION 'Sin identidad'; END IF;
                RETURN 1;
            END $$;
            REVOKE ALL ON FUNCTION public.prueba_identidad() FROM PUBLIC;
            """);
        var conGuarda = await CatalogoAsync();
        conGuarda.Except(despues).Should().ContainSingle();
        SinGuarda(despues, conGuarda).Should().BeEmpty();

        await contexto.Database.ExecuteSqlRawAsync("""
            CREATE OR REPLACE FUNCTION public.prueba_identidad() RETURNS int LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                -- IF public.app_ctx_usuario_id() IS NULL THEN RAISE EXCEPTION 'Sin identidad'; END IF;
                PERFORM public.app_ctx_usuario_id();
                RETURN 1;
            END $$;
            CREATE FUNCTION public.prueba_identidad(integer) RETURNS int LANGUAGE sql SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp AS $$ SELECT $1 $$;
            REVOKE ALL ON FUNCTION public.prueba_identidad(integer) FROM PUBLIC;
            CREATE FUNCTION public.prueba_identidad(text) RETURNS int LANGUAGE plpgsql SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp AS $$
            BEGIN
                IF public.app_ctx_usuario_id() IS NULL THEN RAISE EXCEPTION 'Sin identidad'; END IF;
                RETURN 1;
            EXCEPTION WHEN OTHERS THEN
                RETURN 1;
            END $$;
            REVOKE ALL ON FUNCTION public.prueba_identidad(text) FROM PUBLIC;
            """);
        SinGuarda(conGuarda, await CatalogoAsync()).Should().BeEquivalentTo(
            ["public.prueba_identidad()", "public.prueba_identidad(integer)", "public.prueba_identidad(text)"]);
    }

    private sealed record Funcion(string Firma, string Definicion, string Propietario, string Permisos, string Cuerpo);

    private async Task<List<Funcion>> CatalogoAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = """
            SELECT format('%I.%I(%s)', n.nspname, p.proname, oidvectortypes(p.proargtypes)),
                   pg_get_functiondef(p.oid), pg_get_userbyid(p.proowner), coalesce(p.proacl::text, ''), p.prosrc
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prosecdef AND p.prokind IN ('f', 'p')
            """;
        await using var lector = await comando.ExecuteReaderAsync();
        var funciones = new List<Funcion>();
        while (await lector.ReadAsync())
            funciones.Add(new Funcion(lector.GetString(0), lector.GetString(1), lector.GetString(2), lector.GetString(3), lector.GetString(4)));
        return funciones;
    }

    private static IEnumerable<string> SinGuarda(IEnumerable<Funcion> antes, IEnumerable<Funcion> despues) =>
        despues.Except(antes).Where(f => !RechazaSinUsuario(f.Cuerpo)).Select(f => f.Firma);

    // Patrón conservador de las migraciones Inbound. app_ctx_usuario_id procede de app_contexto_validado.
    // No basta con leerlo, mencionarlo en un literal o comprobarlo después de la operación.
    private static bool RechazaSinUsuario(string cuerpo)
    {
        var sql = Regex.Replace(cuerpo, @"--[^\r\n]*|/\*[\s\S]*?\*/|'(?:''|[^'])*'|\$(\w*)\$[\s\S]*?\$\1\$",
            m => m.Value[0] is '-' or '/' ? " " : "?", RegexOptions.CultureInvariant);
        sql = Regex.Replace(sql, @"\s+", " ").Trim().ToLowerInvariant();
        // Si el propio bloque captura el rechazo, el prefijo ya no garantiza que la función salga.
        // Los manejadores de excepciones requieren revisar el flujo completo.
        if (Regex.IsMatch(sql, @"\bexception when\b", RegexOptions.CultureInvariant))
            return false;

        const string rol = @"if not exists \(select 1 from pg_catalog\.pg_roles where rolname = current_user and \(rolsuper or rolbypassrls\)\) then raise exception \?, current_user; end if; ";
        const string contexto = @"not coalesce\(public\.app_ctx_valido\(\), false\) or public\.app_ctx_tenant_id\(\) is null or ";
        return Regex.IsMatch(sql,
            @"^(?:#variable_conflict use_column )?(?:declare (?:\w+ [\w.]+(?:\[\])?; )+)?begin " +
            $"(?:{rol})?if (?:{contexto})?" +
            @"public\.app_ctx_usuario_id\(\) is null then (?:raise exception \?(?: using errcode = \?)?|return(?: null)?); end if;",
            RegexOptions.CultureInvariant);
    }
}
