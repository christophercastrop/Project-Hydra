using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Índice de documentos por validar del Tenant TCE (B-21b; IN-D7 y D-4) bajo <c>cae_app_runtime</c> con contexto firmado.
/// TCE y OTRO_TCE son Tenants del Cliente empresarial, cada uno con su contrato de acceso y su tipo de documento (TCE tiene
/// dos contratos); TEC es el Tenant de la Empresa contratista, propietario de los Documentos, que el índice solo nombra por
/// id y sin FK. Aquí no hay escritor (el procesador es B-12b): las pruebas escriben como lo haría él, con EF o con el
/// INSERT ... ON CONFLICT que hace idempotente su escritura. Cada mutación que mata una prueba va en su comentario.
/// </summary>
public class PendientesValidacionInboundBajoRuntimeTests : IAsyncLifetime
{
    private const string Tabla = "PendientesValidacionInbound";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioOtroTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();

    // Ids del Tenant TEC: el índice no los resuelve (sin FK), así que no hace falta sembrarlos allí.
    private readonly Guid _documento = Guid.CreateVersion7();
    private readonly Guid _otroDocumento = Guid.CreateVersion7();
    private readonly Guid _ana = Guid.CreateVersion7();

    private Guid _contrato;
    private Guid _segundoContrato;
    private Guid _tipo;
    private Guid _contratoOtroTce;
    private Guid _tipoOtroTce;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioOtroTce, _otroTce.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            await contexto.SaveChangesAsync();
        }

        (_contrato, _segundoContrato, _tipo) = await SembrarTenantTceAsync(_tce.Id, "B10380186");
        (_contratoOtroTce, _, _tipoOtroTce) = await SembrarTenantTceAsync(_otroTce.Id, "B10380210");
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Cada_Tenant_TCE_ve_solo_su_indice_y_el_Tenant_TEC_no_ve_ninguno()
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, _tipo);
        await IndexarAsync(_otroTce.Id, _usuarioOtroTce, _contratoOtroTce, _documento, _ana, _tipoOtroTce);

        // Mata: una política que no aísle por Tenant (USING true) o que deje leer al Tenant de origen.
        (await ContarAsync(_tce.Id, _usuarioTce)).Should().Be(1);
        (await ContarAsync(_otroTce.Id, _usuarioOtroTce)).Should().Be(1);
        (await ContarAsync(_tec.Id, _usuarioTec)).Should().Be(0);
    }

    [Fact]
    public async Task Ningun_Tenant_TCE_escribe_en_el_indice_de_otro()
    {
        // Mata: un WITH CHECK que no compare el TenantId con el del contexto firmado.
        (await FallaComoAsync(_tce.Id, _usuarioTce, Insertar(_otroTce.Id, _contratoOtroTce, _documento, _tipoOtroTce)))
            .SqlState.Should().Be("42501");
        (await FilasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task El_contrato_y_el_tipo_son_siempre_del_propio_Tenant_TCE()
    {
        // Mata: FK simples sobre el Id en lugar de compuestas con TenantId (TCE apuntaría al contrato o al tipo de OTRO_TCE).
        (await FallaComoAsync(_tce.Id, _usuarioTce, Insertar(_tce.Id, _contratoOtroTce, _documento, null)))
            .SqlState.Should().Be("23503");
        (await FallaComoAsync(_tce.Id, _usuarioTce, Insertar(_tce.Id, _contrato, _documento, _tipoOtroTce)))
            .SqlState.Should().Be("23503");
        (await FilasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task La_escritura_del_procesador_es_idempotente_por_contrato_y_Documento()
    {
        var conflicto = Insertar(_tce.Id, _contrato, _documento, _tipo) +
                        """ ON CONFLICT ("TenantId", "ContratoAccesoId", "DocumentoOrigenId") WHERE "Estado" = 'PendienteDeVeredicto' DO NOTHING""";

        await EjecutarComoAsync(_tce.Id, _usuarioTce, conflicto);
        await EjecutarComoAsync(_tce.Id, _usuarioTce, conflicto);

        // Mata: quitar el índice único filtrado IX_PendientesValidacionInbound_UnaPendiente (el ON CONFLICT dejaría de tener
        // árbitro y fallaría con 42P10) o cambiar sus columnas o su filtro.
        (await FilasAsync()).Should().ContainSingle();
        (await FallaComoAsync(_tce.Id, _usuarioTce, Insertar(_tce.Id, _contrato, _documento, _tipo)))
            .SqlState.Should().Be("23505");

        // Mata: quitar ContratoAccesoId o DocumentoOrigenId del índice único (el mismo Documento por otro contrato, u otro
        // Documento por el mismo contrato, chocarían).
        await EjecutarComoAsync(_tce.Id, _usuarioTce, Insertar(_tce.Id, _segundoContrato, _documento, _tipo));
        await EjecutarComoAsync(_tce.Id, _usuarioTce, Insertar(_tce.Id, _contrato, _otroDocumento, _tipo));
        (await FilasAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Una_entrada_resuelta_deja_volver_a_indexar_el_mismo_Documento()
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, null, _tipo);
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).Retirar(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, null, _tipo);

        // Mata: un índice único sin el filtro de Estado (la historia resuelta bloquearía la nueva entrada).
        (await FilasAsync()).Select(f => f.Estado).Should().BeEquivalentTo(
            [nameof(EstadoPendienteValidacionInbound.Retirado), nameof(EstadoPendienteValidacionInbound.PendienteDeVeredicto)]);
    }

    [Fact]
    public async Task El_runtime_no_borra_ni_reescribe_la_procedencia_y_una_entrada_sale_una_sola_vez()
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, _tipo);

        // Mata: GRANT DELETE, o un UPDATE más amplio que Estado, ResueltoEnUtc y TipoDocumentoId.
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""DELETE FROM public."{Tabla}" """)).SqlState.Should().Be("42501");
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."{Tabla}" SET "DocumentoOrigenId" = '{_otroDocumento}'"""))
            .SqlState.Should().Be("42501");

        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).ResolverConVeredicto(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        // Mata: quitar del disparador la rama de la fila ya resuelta (una entrada con veredicto volvería a la cola, o pasaría
        // a retirada pisando el momento).
        (await FallaComoAsync(_tce.Id, _usuarioTce,
                $"""UPDATE public."{Tabla}" SET "Estado" = 'PendienteDeVeredicto', "ResueltoEnUtc" = NULL"""))
            .SqlState.Should().Be("23514");
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."{Tabla}" SET "Estado" = 'Retirado'"""))
            .SqlState.Should().Be("23514");
        (await FilasAsync()).Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoPendienteValidacionInbound.ConVeredicto));
    }

    [Fact]
    public async Task El_tipo_se_corresponde_mientras_la_entrada_esta_pendiente_y_solo_con_un_tipo_propio()
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, null);

        // Mata: quitar "TipoDocumentoId" del GRANT UPDATE por columna (la correspondencia que llega tarde no podría escribirse
        // y el selector reclamaría lo ya subido, IN-D7), o protegerlo en el disparador mientras la entrada está pendiente.
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).CorresponderTipo(_tipo);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
            (await contexto.PendientesValidacionInbound.SingleAsync()).TipoDocumentoId.Should().Be(_tipo);

        // Mata: una FK simple sobre el Id del tipo (el UPDATE apuntaría a un tipo de OTRO_TCE).
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."{Tabla}" SET "TipoDocumentoId" = '{_tipoOtroTce}'"""))
            .SqlState.Should().Be("23503");

        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).ResolverConVeredicto(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        // Mata: quitar del disparador la rama de la fila ya resuelta (el tipo de una entrada fuera del índice cambiaría).
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."{Tabla}" SET "TipoDocumentoId" = NULL"""))
            .SqlState.Should().Be("23514");
    }

    [Theory]
    [InlineData("Id")]
    [InlineData("TenantId")]
    [InlineData("ContratoAccesoId")]
    [InlineData("DocumentoOrigenId")]
    [InlineData("TrabajadorOrigenId")]
    [InlineData("IndexadoEnUtc")]
    [InlineData("SubidoEnUtc")]
    public async Task Ni_el_propietario_reescribe_la_procedencia_de_una_entrada_pendiente(string columna)
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, _tipo);
        var valor = columna switch
        {
            "TenantId" => $"'{_otroTce.Id}'",
            "ContratoAccesoId" => $"'{_segundoContrato}'",
            "IndexadoEnUtc" => "\"IndexadoEnUtc\" - interval '1 minute'",
            "SubidoEnUtc" => "\"IndexadoEnUtc\" - interval '1 minute'",
            _ => $"'{Guid.CreateVersion7()}'",
        };

        // Mata: quitar del disparador la comparación de esa columna (IS DISTINCT FROM). Al runtime ya lo para el privilegio
        // por columna; esta es la defensa para el propietario y para un GRANT futuro más amplio.
        (await FallaComoPropietarioAsync($"""UPDATE public."{Tabla}" SET "{columna}" = {valor}"""))
            .SqlState.Should().Be("23514");
    }

    [Fact]
    public async Task Revertir_no_puede_borrar_la_fecha_de_subida_del_original()
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var ahora = DateTime.UtcNow;
        var subida = ahora.AddDays(-1);
        contexto.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(
            new(_contrato, _documento), _ana, _tipo, ahora, subida));
        await contexto.SaveChangesAsync();
        var leida = await contexto.PendientesValidacionInbound.AsNoTracking().SingleAsync();
        leida.SubidoEnUtc!.Value.Should().BeCloseTo(subida, TimeSpan.FromMicroseconds(1));
        var migracion = new global::CaeManager.Migrations.PostgreSQL.Migrations.SubidaOriginalPendienteInbound();
        var comandos = contexto.GetService<IMigrationsSqlGenerator>().Generate(migracion.DownOperations);
        var sql = string.Join(Environment.NewLine, comandos.Select(c => c.CommandText));
        (await FallaComoPropietarioAsync(sql)).ConstraintName.Should().Be("CK_PendientesValidacionInbound_ReversionSinSubida");
    }

    [Fact]
    public async Task El_indice_deniega_una_subida_posterior_a_la_indexacion()
    {
        var error = await FallaComoAsync(_tce.Id, _usuarioTce,
            $"""INSERT INTO public."{Tabla}" ("Id", "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "IndexadoEnUtc", "SubidoEnUtc", "Estado") VALUES ('{Guid.CreateVersion7()}', '{_tce.Id}', '{_contrato}', '{_documento}', now(), now() + interval '1 second', 'PendienteDeVeredicto')""");
        error.SqlState.Should().Be("23514");
        error.ConstraintName.Should().Be("CK_PendientesValidacionInbound_SubidaNoPosterior");
    }

    [Fact]
    public async Task Salir_del_indice_exige_un_estado_de_la_lista_con_su_momento_y_no_anterior_a_la_entrada()
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, _tipo);

        // Mata: quitar CK_PendientesValidacionInbound_Estado (texto libre en el estado; el disparador solo mira el estado al
        // nacer y la fila ya resuelta).
        (await FallaComoAsync(_tce.Id, _usuarioTce,
                $"""UPDATE public."{Tabla}" SET "Estado" = 'Ana Pérez subió su PRL', "ResueltoEnUtc" = now()"""))
            .SqlState.Should().Be("23514");
        // Mata: quitar CK_PendientesValidacionInbound_ResueltoSegunEstado (una retirada sin momento).
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."{Tabla}" SET "Estado" = 'Retirado'"""))
            .SqlState.Should().Be("23514");
        // Mata: quitar CK_PendientesValidacionInbound_ResueltoNoAnterior.
        (await FallaComoAsync(_tce.Id, _usuarioTce,
                $"""UPDATE public."{Tabla}" SET "Estado" = 'Retirado', "ResueltoEnUtc" = "IndexadoEnUtc" - interval '1 second'"""))
            .SqlState.Should().Be("23514");
        (await FilasAsync()).Should().ContainSingle().Which.Estado.Should().Be(nameof(EstadoPendienteValidacionInbound.PendienteDeVeredicto));
    }

    [Fact]
    public async Task Una_entrada_nace_pendiente_aunque_la_escriba_el_propietario()
    {
        // Mata: quitar la rama INSERT del disparador (historia fabricada: una fila que nace ya retirada).
        (await FallaComoPropietarioAsync(
                $"""INSERT INTO public."{Tabla}" ("Id", "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "IndexadoEnUtc", "Estado", "ResueltoEnUtc") VALUES ('{Guid.CreateVersion7()}', '{_tce.Id}', '{_contrato}', '{_documento}', now(), 'Retirado', now())"""))
            .SqlState.Should().Be("23514");
        (await FilasAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Los_privilegios_del_indice_son_los_declarados()
    {
        // Mata: cualquier GRANT de más o de menos sobre PendientesValidacionInbound.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        async Task<bool> TieneAsync(string rol, string privilegio)
        {
            await using var orden = new NpgsqlCommand($"SELECT has_table_privilege('{rol}', 'public.\"{Tabla}\"', '{privilegio}')", conexion);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }
        async Task<bool> TieneColumnaAsync(string rol, string columna)
        {
            await using var orden = new NpgsqlCommand(
                $"SELECT has_column_privilege('{rol}', 'public.\"{Tabla}\"', '{columna}', 'UPDATE')", conexion);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        (await TieneAsync("cae_app_runtime", "SELECT")).Should().BeTrue();
        (await TieneAsync("cae_app_runtime", "INSERT")).Should().BeTrue("el procesador del Tenant TCE indexa bajo el runtime");
        (await TieneAsync("cae_app_runtime", "DELETE")).Should().BeFalse("el índice no se borra: se resuelve");
        (await TieneAsync("cae_app_runtime", "TRUNCATE")).Should().BeFalse();
        (await TieneAsync("cae_app_runtime", "UPDATE")).Should().BeFalse("solo UPDATE por columna");
        (await TieneColumnaAsync("cae_app_runtime", "Estado")).Should().BeTrue();
        (await TieneColumnaAsync("cae_app_runtime", "ResueltoEnUtc")).Should().BeTrue();
        (await TieneColumnaAsync("cae_app_runtime", "TipoDocumentoId")).Should().BeTrue("la correspondencia puede llegar tarde");
        foreach (var columna in new[] { "Id", "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "TrabajadorOrigenId", "IndexadoEnUtc", "SubidoEnUtc" })
            (await TieneColumnaAsync("cae_app_runtime", columna)).Should().BeFalse(columna);
        (await TieneAsync("cae_app_soporte", "SELECT")).Should().BeTrue();
        foreach (var p in new[] { "INSERT", "UPDATE", "DELETE" })
            (await TieneAsync("cae_app_soporte", p)).Should().BeFalse(p);
        foreach (var p in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
            (await TieneAsync("cae_app_aprovisionamiento", p)).Should().BeFalse(p);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_Down_se_niega_con_entradas_de_otros_Tenants_aunque_el_propietario_no_evite_la_RLS(bool conTenantTecFijado)
    {
        await IndexarAsync(_tce.Id, _usuarioTce, _contrato, _documento, _ana, _tipo);
        await IndexarAsync(_otroTce.Id, _usuarioOtroTce, _contratoOtroTce, _documento, _ana, _tipoOtroTce);

        // Mata: contar con FORCE puesto, o quitar FORCE después de contar. Un propietario sin SUPERUSER ni BYPASSRLS, sin
        // Tenant en el contexto o con el de TEC (que no ve ninguna), no vería las entradas de TCE y OTRO_TCE y el Down las
        // borraría. Quitar solo el NO FORCE también lo mata: la negativa por RLS activa da otro mensaje.
        var (error, _) = await NegarDownComoRolDePruebaAsync(propietario: true, conTenantTecFijado ? _tec.Id : null);

        error.Should().NotBeNull("hay entradas de TCE y de OTRO_TCE");
        error!.MessageText.Should().Contain("hay entradas en el índice de pendientes");
    }

    [Fact]
    public async Task Sin_entradas_el_Down_del_propietario_sin_BYPASSRLS_pasa_porque_quita_FORCE()
    {
        // Mata: quitar el NO FORCE (con FORCE la RLS sigue activa para el propietario y la guarda se niega aunque no haya
        // nada). Control positivo de la prueba anterior: la negativa de allí es por las entradas y no por el rol.
        var (error, forceTrasLaGuarda) = await NegarDownComoRolDePruebaAsync(propietario: true, tenantFijado: null);

        error.Should().BeNull();
        forceTrasLaGuarda.Should().BeFalse("la guarda quita FORCE dentro de la transacción del Down");
        (await ForceDelIndiceAsync()).Should().BeTrue("la transacción se deshizo y la tabla vuelve a tener FORCE");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_rol_que_no_es_propietario_no_pasa_la_guarda_del_Down_ni_con_BYPASSRLS(bool bypassRls)
    {
        // Mata: saltarse el NO FORCE cuando el rol no es propietario y contar igualmente (sin BYPASSRLS, cero filas siempre).
        // El rol tiene DELETE de tabla para que el LOCK pase y lo pare el ALTER, no el privilegio del LOCK. Con BYPASSRLS
        // vería todas las filas, pero tampoco podría borrar la tabla: falla cerrada igual, antes de contar.
        var (error, _) = await NegarDownComoRolDePruebaAsync(propietario: false, tenantFijado: null, bypassRls);

        error.Should().NotBeNull("sin ser propietario no puede garantizar que ve todas las entradas: falla cerrada");
        error!.SqlState.Should().Be("42501");
        error.MessageText.Should().Contain("must be owner", "lo para el ALTER, no el LOCK ni la negativa por RLS activa");
    }

    private sealed record Fila(Guid TenantId, Guid ContratoAccesoId, Guid DocumentoOrigenId, string Estado);

    // La guarda del Down bajo un rol de prueba sin SUPERUSER (y sin BYPASSRLS, salvo que se pida), como el propietario de
    // una base que no es superusuario. Miembro de cae_app_runtime para que la política (llama a app_ctx_tenant_id) se evalúe
    // y no falle por privilegios, como para ese propietario; si no es propietario, con DELETE de tabla para que el LOCK
    // pase. Todo en una transacción que se deshace: el rol es de clúster y no debe quedar. Devuelve el error de la guarda,
    // o, si pasa, si la tabla sigue con FORCE dentro de la transacción.
    private async Task<(PostgresException? Error, bool? ForceTrasLaGuarda)> NegarDownComoRolDePruebaAsync(
        bool propietario, Guid? tenantFijado, bool bypassRls = false)
    {
        var rol = "prueba_down_pendientes_" + Guid.NewGuid().ToString("N")[..12];
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        if (tenantFijado is { } tenant)
            await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, local: true, transaccion: transaccion);
        await using (var preparar = new NpgsqlCommand(
            $"CREATE ROLE {rol} NOLOGIN NOSUPERUSER {(bypassRls ? "BYPASSRLS" : "NOBYPASSRLS")}; GRANT cae_app_runtime TO {rol}; " +
            (propietario
                ? $"ALTER TABLE public.\"{Tabla}\" OWNER TO {rol}; "
                : $"GRANT DELETE ON TABLE public.\"{Tabla}\" TO {rol}; ") +
            $"SET LOCAL ROLE {rol};", conexion, transaccion))
            await preparar.ExecuteNonQueryAsync();

        PostgresException? error = null;
        bool? force = null;
        try
        {
            await using var negar = new NpgsqlCommand(
                global::CaeManager.Migrations.PostgreSQL.Migrations.AnadeIndicePendientesValidacionInbound.NegarDownConDatos,
                conexion, transaccion);
            await negar.ExecuteNonQueryAsync();
            await using var consulta = new NpgsqlCommand(
                $"""SELECT relforcerowsecurity FROM pg_catalog.pg_class WHERE oid = 'public."{Tabla}"'::regclass""",
                conexion, transaccion);
            force = (bool)(await consulta.ExecuteScalarAsync())!;
        }
        catch (PostgresException e)
        {
            error = e;
        }

        await transaccion.RollbackAsync();
        return (error, force);
    }

    private async Task<bool> ForceDelIndiceAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand(
            $"""SELECT relforcerowsecurity FROM pg_catalog.pg_class WHERE oid = 'public."{Tabla}"'::regclass""", conexion);
        return (bool)(await consulta.ExecuteScalarAsync())!;
    }

    private async Task<(Guid Contrato, Guid SegundoContrato, Guid Tipo)> SembrarTenantTceAsync(Guid tenantId, string cif)
    {
        await using var contexto = Contexto(tenantId);
        var propia = new Empresa("Cliente empresarial propia", cif);
        var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(propia, contratistaLocal);
        var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
        contexto.Centros.Add(centro);
        var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        Guid Contrato()
        {
            var c = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
            c.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(c);
            return c.Id;
        }

        var (contrato, segundo) = (Contrato(), Contrato());
        await contexto.SaveChangesAsync();
        return (contrato, segundo, tipo.Id);
    }

    private async Task IndexarAsync(Guid tenant, Guid usuario, Guid contrato, Guid documento, Guid? trabajador, Guid? tipo)
    {
        await using var contexto = Contexto(tenant, usuario);
        contexto.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(
            new PendienteValidacionInbound.Procedencia(contrato, documento), trabajador, tipo, DateTime.UtcNow));
        await contexto.SaveChangesAsync();
    }

    private string Insertar(Guid tenant, Guid contrato, Guid documento, Guid? tipo) =>
        $"""INSERT INTO public."{Tabla}" ("Id", "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "TrabajadorOrigenId", "TipoDocumentoId", "IndexadoEnUtc", "Estado") VALUES ('{Guid.CreateVersion7()}', '{tenant}', '{contrato}', '{documento}', '{_ana}', {(tipo is { } t ? $"'{t}'" : "NULL")}, now(), 'PendienteDeVeredicto')""";

    // Como propietario, que evita la RLS: lo que hay de verdad en la tabla, de todos los Tenants.
    private async Task<List<Fila>> FilasAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            $"""SELECT "TenantId", "ContratoAccesoId", "DocumentoOrigenId", "Estado" FROM public."{Tabla}" """, conexion);
        var filas = new List<Fila>();
        await using var lector = await orden.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            filas.Add(new Fila(lector.GetGuid(0), lector.GetGuid(1), lector.GetGuid(2), lector.GetString(3)));
        return filas;
    }

    private async Task<long> ContarAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.OpenConnectionAsync();
        await using var orden = new NpgsqlCommand($"""SELECT count(*) FROM public."{Tabla}" """,
            (NpgsqlConnection)contexto.Database.GetDbConnection());
        return (long)(await orden.ExecuteScalarAsync())!;
    }

    private async Task EjecutarComoAsync(Guid tenant, Guid usuario, string sql)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.ExecuteSqlRawAsync(sql);
    }

    private async Task<PostgresException> FallaComoAsync(Guid tenant, Guid usuario, string sql)
    {
        await using var contexto = Contexto(tenant, usuario);
        return (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sql))
            .Should().ThrowAsync<PostgresException>()).Which;
    }

    private async Task<PostgresException> FallaComoPropietarioAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        return (await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>()).Which;
    }

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            Email = $"{id:N}@caemanager.local",
            NormalizedEmail = $"{id:N}@CAEMANAGER.LOCAL",
            NombreCompleto = "Usuario",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    // Sin usuario: identidad propietaria (siembra). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
