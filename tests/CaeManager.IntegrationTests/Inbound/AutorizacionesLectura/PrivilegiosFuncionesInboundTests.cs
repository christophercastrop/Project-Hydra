using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using MigracionesPg = CaeManager.Migrations.PostgreSQL.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Invariantes sin lista de las funciones Inbound <c>SECURITY DEFINER</c>, leídos del catálogo de una base migrada: valen
/// para toda función de <c>public</c> con <c>inbound</c> en el nombre, también para la que añada mañana una migración, y no
/// hay que tocar este test al crear una.
///
/// <para>
/// La matriz de EXECUTE por rol de cada función (pública, sin consumidor, sin GRANT todavía o auxiliar) no está aquí a
/// propósito: ya la fija <see cref="LecturaInboundBajoRuntimeTests.Las_funciones_cumplen_su_contrato_de_privilegios"/>, y una
/// segunda lista obligaría a clasificar cada función nueva en dos sitios. La de <c>app_operacion_inbound_amparada</c>, que no
/// lleva el prefijo <c>app_inbound_</c>, la fija <c>FuncionAmparoInboundBajoRuntimeTests</c>.
/// </para>
/// </summary>
public class PrivilegiosFuncionesInboundTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);
    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    private const string SearchPathFijo = "search_path=pg_catalog, pg_temp";

    [Theory]
    [InlineData(typeof(MigracionesPg.RegistraPropuestaCiegaInbound))]
    [InlineData(typeof(MigracionesPg.IdiomasFormularioCentroTec))]
    [InlineData(typeof(MigracionesPg.ArchivoFormularioCentroTec))]
    [InlineData(typeof(MigracionesPg.SolicitudesExcepcionAcceso))]
    [InlineData(typeof(MigracionesPg.CadenaVersionesValidadasInbound))]
    [InlineData(typeof(MigracionesPg.AnadeLecturaIndicePendientesInbound))]
    public async Task Up_rechaza_al_migrador_sin_autoridad_antes_de_crear_la_funcion(Type tipo)
    {
        var migracion = (Migration)Activator.CreateInstance(tipo)!;
        var primera = Assert.IsType<SqlOperation>(migracion.UpOperations[0]);
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        await using var rol = new NpgsqlCommand("SET LOCAL ROLE cae_app_runtime", conexion, tx);
        await rol.ExecuteNonQueryAsync();
        await using var comando = new NpgsqlCommand(primera.Sql, conexion, tx);
        var error = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());
        error.SqlState.Should().Be("42501");
        error.MessageText.Should().Contain("propietario de las funciones Inbound");
    }

    /// <summary>
    /// Toda función de <c>public</c> con <c>inbound</c> en el nombre (<c>app_inbound_*</c>, <c>app_operacion_inbound_amparada</c>
    /// y las de trigger como <c>app_evidencias_inbound_*</c>), sin filtrar por <c>prosecdef</c>, para que el control positivo
    /// vea también las INVOKER. La firma (<c>oidvectortypes</c>) distingue sobrecargas. El EXECUTE de PUBLIC sale de
    /// <c>aclexplode</c> sobre el ACL o, si es nulo, sobre el ACL por defecto de una función, que concede EXECUTE a PUBLIC:
    /// una función recién creada sin <c>REVOKE</c> lo tiene.
    /// </summary>
    private const string ConsultaFunciones = """
        SELECT p.proname || '(' || oidvectortypes(p.proargtypes) || ')',
               p.prosecdef, coalesce(array_to_string(p.proconfig, ';'), ''),
               p.proowner = (SELECT relowner FROM pg_class WHERE oid = 'public."ContratosAcceso"'::regclass),
               EXISTS (SELECT FROM aclexplode(coalesce(p.proacl, acldefault('f', p.proowner))) a
                       WHERE a.grantee = 0 AND a.privilege_type = 'EXECUTE')
        FROM pg_proc p
        WHERE p.pronamespace = 'public'::regnamespace
          AND (strpos(lower(p.proname), 'inbound') > 0 OR p.proname = 'app_exigir_asignacion_excepcion_acceso')
        """;

    private sealed record Funcion(string Firma, bool Definer, string Configuracion, bool PropietarioDeLasTablas, bool Publica);

    private static async Task<List<Funcion>> LeerFuncionesAsync(NpgsqlConnection conexion, NpgsqlTransaction? transaccion = null)
    {
        await using var comando = new NpgsqlCommand(ConsultaFunciones, conexion, transaccion);
        await using var lector = await comando.ExecuteReaderAsync();
        var funciones = new List<Funcion>();
        while (await lector.ReadAsync())
            funciones.Add(new(lector.GetString(0), lector.GetBoolean(1), lector.GetString(2), lector.GetBoolean(3), lector.GetBoolean(4)));
        return funciones;
    }

    /// <summary>Las funciones SECURITY DEFINER que incumplen alguno de los invariantes, con el motivo.</summary>
    private static IEnumerable<string> IncumplimientosDefiner(IEnumerable<Funcion> funciones) =>
        funciones.Where(f => f.Definer).SelectMany(f => new[]
        {
            f.Configuracion == SearchPathFijo ? null
                : $"{f.Firma}: search_path «{f.Configuracion}» en vez de «{SearchPathFijo}»; con public en el camino, un objeto homónimo la secuestraría",
            f.Publica ? $"{f.Firma}: la ejecuta PUBLIC; falta REVOKE ALL ON FUNCTION ... FROM PUBLIC" : null,
            f.PropietarioDeLasTablas ? null
                : $"{f.Firma}: su propietario no es el de las tablas; corre con otra identidad que la que las migraciones prevén",
        }).OfType<string>();

    /// <summary>
    /// Una función SECURITY DEFINER corre con la identidad de su propietario, que salta la RLS de las tablas Inbound; por eso
    /// su <c>search_path</c> tiene que estar fijo, nadie fuera de los roles a los que se concede explícitamente puede
    /// llamarla, y su propietario es el de las tablas y no un rol de la aplicación.
    ///
    /// <para>
    /// Sensibilidad del detector, dentro de una transacción que se deshace: una función <c>app_inbound_*</c> SECURITY DEFINER
    /// creada sin <c>SET search_path</c> ni <c>REVOKE</c> (EXECUTE a PUBLIC por defecto) y cedida a <c>cae_app_runtime</c>
    /// tiene que salir con los tres incumplimientos. Así el verde de la base real no puede venir de una consulta que no ve
    /// las funciones o de una comprobación que no puede fallar.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Toda_funcion_Inbound_SECURITY_DEFINER_tiene_search_path_fijo_el_propietario_de_las_tablas_y_no_la_ejecuta_PUBLIC()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();

        var funciones = await LeerFuncionesAsync(conexion);
        funciones.Should().Contain(f => f.Definer, "control positivo: la consulta ve las funciones SECURITY DEFINER de Inbound");
        funciones.Should().Contain(f => !f.Definer, "control positivo: la consulta ve también las auxiliares SECURITY INVOKER");
        IncumplimientosDefiner(funciones).Should().BeEmpty();

        await using var transaccion = await conexion.BeginTransactionAsync();
        await using (var crear = new NpgsqlCommand("""
            CREATE FUNCTION public.app_inbound_sonda_del_detector() RETURNS integer
                LANGUAGE sql SECURITY DEFINER AS 'SELECT 1';
            ALTER FUNCTION public.app_inbound_sonda_del_detector() OWNER TO cae_app_runtime;
            """, conexion, transaccion))
            await crear.ExecuteNonQueryAsync();

        var conSonda = await LeerFuncionesAsync(conexion, transaccion);
        IncumplimientosDefiner(conSonda).Where(i => i.StartsWith("app_inbound_sonda_del_detector()", StringComparison.Ordinal))
            .Should().HaveCount(3, "el detector tiene que ver el search_path suelto, el EXECUTE de PUBLIC y el propietario ajeno a las tablas");
        await transaccion.RollbackAsync();
    }
}
