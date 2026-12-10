using CaeManager.Application.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.EvidenciasInbound;

/// <summary>
/// El veredicto previo a la copia (B-22) bajo <c>cae_app_runtime</c> con contexto firmado: RLS forzada con una política,
/// privilegios exactos (sin DELETE y UPDATE solo de la transición), el disparador <c>TR_VeredictosInbound_SoloAvanza</c>
/// (nace en ventana, lo registra y lo deshace el usuario del contexto, una sola transición) y los CHECK de la ventana y de
/// cada estado. El Tenant TCE es el Tenant propietario del veredicto; el otro Tenant no lo ve ni lo cambia.
/// </summary>
public class VeredictosInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE");
    private readonly Tenant _otro = new("Otro Tenant TCE");
    private readonly Guid _gestora = Guid.NewGuid();
    private readonly Guid _otroGestor = Guid.NewGuid();
    private readonly Guid _usuarioOtroTenant = Guid.NewGuid();
    private Guid _contrato;
    private Guid _tipo;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tce, _otro);
        var gestorCae = await contexto.Roles.Where(r => r.Name == Roles.GestorCae).Select(r => r.Id).SingleAsync();
        Cuenta(contexto, _gestora, _tce.Id, gestorCae);
        Cuenta(contexto, _otroGestor, _tce.Id, gestorCae);
        Cuenta(contexto, _usuarioOtroTenant, _otro.Id, gestorCae);

        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.AddRange(cliente, contratista);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo del Cliente empresarial");
        contexto.Centros.Add(centro);
        var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador, sensibilidad: SensibilidadDocumental.DatosPersonales);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        (_contrato, _tipo) = (contrato.Id, tipo.Id);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task La_tabla_habilita_y_fuerza_RLS_con_una_sola_politica()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity, p.polname, p.polqual IS NOT NULL, p.polwithcheck IS NOT NULL
            FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.oid = 'public."VeredictosInbound"'::regclass
            """, conexion);
        await using var lector = await orden.ExecuteReaderAsync();

        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue();
        lector.GetBoolean(1).Should().BeTrue();
        lector.GetString(2).Should().Be("aislamiento_tenant");
        lector.GetBoolean(3).Should().BeTrue();
        lector.GetBoolean(4).Should().BeTrue();
        (await lector.ReadAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Los_privilegios_de_tabla_y_columna_son_exactos_por_rol()
    {
        await using var contexto = Contexto(_tce.Id);
        var privilegios = await contexto.Database.SqlQueryRaw<string>("""
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END AS "Value"
                  FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE c.oid = 'public."VeredictosInbound"'::regclass AND a.grantee <> c.relowner
                UNION ALL
                SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type || ':' || att.attname
                       || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END
                  FROM pg_attribute att JOIN pg_class c ON c.oid = att.attrelid
                       CROSS JOIN LATERAL aclexplode(att.attacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
                 WHERE att.attrelid = 'public."VeredictosInbound"'::regclass AND a.grantee <> c.relowner
                """).ToListAsync();

        privilegios.Should().BeEquivalentTo(
            "cae_app_runtime:SELECT", "cae_app_runtime:INSERT", "cae_app_soporte:SELECT",
            "cae_app_runtime:UPDATE:Estado", "cae_app_runtime:UPDATE:DeshechoEnUtc",
            "cae_app_runtime:UPDATE:MaterializadoEnUtc", "cae_app_runtime:UPDATE:DescartadoEnUtc", "cae_app_runtime:UPDATE:EvidenciaId");
    }

    [Fact]
    public async Task La_gestora_lo_registra_y_lo_deshace_dentro_de_la_ventana()
    {
        var id = await RegistrarAsync(_gestora);

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Deshacer(_gestora, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        await using var lectura = Contexto(_tce.Id, _gestora);
        (await lectura.VeredictosInbound.SingleAsync(v => v.Id == id)).Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
    }

    [Fact]
    public async Task Otro_Gestor_CAE_del_mismo_Tenant_no_lo_deshace_aunque_se_salte_el_dominio()
    {
        var id = await RegistrarAsync(_gestora);
        await using var otro = Contexto(_tce.Id, _otroGestor);

        var deshacer = () => otro.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" WHERE "Id" = {id}""");

        (await deshacer.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Un_veredicto_manual_a_nombre_de_otro_usuario_no_se_registra()
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        tce.VeredictosInbound.Add(VeredictoInbound.Validar(Objeto(), ViaVeredictoInbound.Manual, _otroGestor, DateTime.UtcNow));

        var excepcion = ErrorDePostgres((await tce.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task El_otro_Tenant_no_lo_ve_ni_lo_cambia_ni_lo_inserta_en_el_Tenant_TCE()
    {
        var id = await RegistrarAsync(_gestora);
        await using var otro = Contexto(_otro.Id, _usuarioOtroTenant);

        (await otro.VeredictosInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await otro.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" WHERE "Id" = {id}"""))
            .Should().Be(0);
        var insertar = () => InsertarAsync(otro, _tce.Id, _usuarioOtroTenant, DateTime.UtcNow, TimeSpan.FromSeconds(10));
        (await insertar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Nadie_lo_borra_ni_cambia_lo_que_se_decidio()
    {
        var id = await RegistrarAsync(_gestora);
        await using var tce = Contexto(_tce.Id, _gestora);

        var borrar = () => tce.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "VeredictosInbound" WHERE "Id" = {id}""");
        (await borrar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        var reescribir = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Tipo" = 'Rechazado' WHERE "Id" = {id}""");
        (await reescribir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task La_base_admite_un_solo_veredicto_en_ventana_por_Documento_y_contrato()
    {
        var documento = Guid.NewGuid();
        await RegistrarAsync(_gestora, documento);

        var segundo = () => RegistrarAsync(_gestora, documento);

        ErrorDePostgres((await segundo.Should().ThrowAsync<Exception>()).Which).SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task El_CHECK_rechaza_una_ventana_que_no_es_de_diez_segundos()
    {
        await using var tce = Contexto(_tce.Id, _gestora);

        var insertar = () => InsertarAsync(tce, _tce.Id, _gestora, DateTime.UtcNow, TimeSpan.FromSeconds(1));

        var excepcion = (await insertar.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("CK_VeredictosInbound_Ventana");
    }

    [Fact]
    public async Task Deshacer_dentro_de_la_ventana_con_una_hora_que_no_es_la_de_ahora_no_pasa()
    {
        // Mata: aceptar la hora de la transición que escribe la aplicación (la Auditoría registraría una hora falsa).
        var id = await RegistrarAsync(_gestora);
        await using var tce = Contexto(_tce.Id, _gestora);

        var falsificada = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "EfectivoDesdeUtc" WHERE "Id" = {id}""");

        var excepcion = (await falsificada.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public async Task La_base_rechaza_un_veredicto_que_no_nace_ahora_segun_su_reloj(int segundos)
    {
        // Mata: registrar con una hora pasada (nacería vencido y se materializaría sin ventana) o futura (ventana sin fin).
        var registrar = () => RegistrarAsync(_gestora, momento: DateTime.UtcNow.AddSeconds(segundos));

        var excepcion = ErrorDePostgres((await registrar.Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");
    }

    [Fact]
    public async Task Un_veredicto_en_lote_a_nombre_de_otro_usuario_no_se_registra()
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        tce.VeredictosInbound.Add(VeredictoInbound.Validar(Objeto(), ViaVeredictoInbound.Lote, _otroGestor, DateTime.UtcNow));

        var excepcion = ErrorDePostgres((await tce.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Sin_usuario_en_el_contexto_firmado_ni_se_registra_ni_se_deshace()
    {
        // Mata: cambiar app_ctx_usuario_id() por algo que no falle cerrado con NULL (un COALESCE, un = en vez de IS DISTINCT FROM).
        var id = await RegistrarAsync(_gestora);
        await using var sinUsuario = Contexto(_tce.Id, _gestora, new CurrentUserServiceFalso(null, Roles.GestorCae, tenantOrigenId: _tce.Id));

        var insertar = () => InsertarAsync(sinUsuario, _tce.Id, _gestora, DateTime.UtcNow, TimeSpan.FromSeconds(10));
        (await insertar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        var deshacer = () => sinUsuario.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" WHERE "Id" = {id}""");
        (await deshacer.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task No_se_materializa_antes_de_que_acabe_la_ventana_segun_el_reloj_de_la_base()
    {
        // Mata: materializar en el segundo 1 con un MaterializadoEnUtc falsificado, que quitaría a la gestora su Deshacer.
        var documento = Guid.NewGuid();
        var id = await RegistrarAsync(_gestora, documento);
        var evidencia = await EvidenciaAsync(documento);
        await using var tce = Contexto(_tce.Id, _gestora);

        var pronto = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = "EfectivoDesdeUtc", "EvidenciaId" = {evidencia} WHERE "Id" = {id}""");

        var excepcion = (await pronto.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");

        // Mata: descartar en ventana, que quitaría a la gestora su Deshacer.
        var descartar = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Descartado', "DescartadoEnUtc" = "EfectivoDesdeUtc" WHERE "Id" = {id}""");
        (await descartar.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");
    }

    [Fact]
    public async Task Pasada_la_ventana_un_veredicto_sin_efectos_se_descarta_y_libera_su_par()
    {
        // Mata: un veredicto que ya no puede materializarse se queda en ventana para siempre y bloquea su par.
        var documento = Guid.NewGuid();
        var id = await RegistrarAsync(_gestora, documento);
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Descartar(DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        await RegistrarAsync(_gestora, documento);
        await using var lectura = Contexto(_tce.Id, _gestora);
        (await lectura.VeredictosInbound.SingleAsync(v => v.Id == id)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Pasada_la_ventana_no_se_deshace_se_materializa_con_la_evidencia_de_su_par_y_ya_no_cambia()
    {
        var documento = Guid.NewGuid();
        var id = await RegistrarAsync(_gestora, documento);
        var deOtroPar = await EvidenciaAsync(Guid.NewGuid());
        var propia = await EvidenciaAsync(documento);

        // La ventana real: el reloj que cuenta es el de la base.
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        await using (var tarde = Contexto(_tce.Id, _gestora))
        {
            // Mata: deshacer pasada la ventana con un DeshechoEnUtc falsificado dentro de ella.
            var deshacer = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" WHERE "Id" = {id}""");
            var excepcion = (await deshacer.Should().ThrowAsync<PostgresException>()).Which;
            excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");

            // Mata: materializar con la evidencia de otro par (contrato, Documento original) del mismo Tenant.
            var conOtra = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = now(), "EvidenciaId" = {deOtroPar} WHERE "Id" = {id}""");
            (await conOtra.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

            // Mata: materializar con una hora inventada, que la Auditoría registraría como cierta.
            var conOtraHora = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = TIMESTAMPTZ '9999-12-31 00:00:00+00', "EvidenciaId" = {propia} WHERE "Id" = {id}""");
            (await conOtraHora.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_RelojDeLaBase");
        }

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Materializar(propia, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        await using var otraVez = Contexto(_tce.Id, _gestora);
        var revertir = () => otraVez.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc", "MaterializadoEnUtc" = NULL, "EvidenciaId" = NULL WHERE "Id" = {id}""");
        (await revertir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    private VeredictoInbound.Objeto Objeto(Guid? documento = null) =>
        new(_contrato, _otro.Id, documento ?? Guid.NewGuid(), new string('b', 64), _tipo, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));

    private async Task<Guid> RegistrarAsync(Guid usuario, Guid? documento = null, DateTime? momento = null)
    {
        await using var tce = Contexto(_tce.Id, usuario);
        var veredicto = VeredictoInbound.Rechazar(Objeto(documento), ViaVeredictoInbound.Manual,
            CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha.", usuario, momento ?? DateTime.UtcNow);
        tce.VeredictosInbound.Add(veredicto);
        await tce.SaveChangesAsync();
        return veredicto.Id;
    }

    private async Task<Guid> EvidenciaAsync(Guid documento)
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato, _otro.Id, documento, _contrato), _tipo,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista", "B10380194"), new DateOnly(2026, 1, 1), null,
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{_tce.Id:N}/evidencia.pdf", new string('a', EvidenciaInbound.LongitudHuellaSha256)),
            _gestora, DateTime.UtcNow);
        tce.EvidenciasInbound.Add(evidencia);
        await tce.SaveChangesAsync();
        return evidencia.Id;
    }
    // Escribe sin el dominio, con los ids del Tenant TCE: así lo que falla es la RLS o el CHECK, no una FK.
    private Task<int> InsertarAsync(CaeManagerDbContext contexto, Guid tenant, Guid usuario, DateTime registrado, TimeSpan ventana) =>
        contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "VeredictosInbound"
                ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "Tipo", "Via", "FechaEmisionVista",
                 "RegistradoPorUsuarioId", "RegistradoEnUtc", "EfectivoDesdeUtc", "Estado")
            VALUES ({Guid.NewGuid()}, {tenant}, {_contrato}, {_otro.Id}, {Guid.NewGuid()}, {_tipo}, 'Validado', 'Manual', DATE '2026-01-01',
                    {usuario}, {registrado}, {registrado + ventana}, 'EnVentana')
            """);

    // SaveChanges y ExecuteUpdate envuelven el error de PostgreSQL; el SQL directo lo lanza tal cual.
    private static PostgresException ErrorDePostgres(Exception excepcion)
    {
        for (var actual = excepcion; actual is not null; actual = actual.InnerException)
        {
            if (actual is PostgresException postgres)
                return postgres;
        }

        throw new InvalidOperationException("Se esperaba un error de PostgreSQL", excepcion);
    }

    private static CurrentUserServiceFalso Usuario(Guid tenant, Guid usuario) =>
        new(usuario, Roles.GestorCae, tenantOrigenId: tenant, papel: PapelActivo.TenantDeOrigen);

    private static void Cuenta(CaeManagerDbContext contexto, Guid id, Guid tenantId, Guid rolId)
    {
        contexto.Users.Add(new ApplicationUser
        {
            Id = id,
            TenantId = tenantId,
            NombreCompleto = "Usuario",
            UserName = $"{id:N}@caemanager.local",
            NormalizedUserName = $"{id:N}@CAEMANAGER.LOCAL",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
        });
        contexto.UserRoles.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = rolId });
    }

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, CurrentUserServiceFalso? usuarioActual = null)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (usuario is { } id)
        {
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(id))),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), usuarioActual ?? Usuario(tenantId, id),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls), new TenantSelladoInterceptor(tenant),
                new ConcurrenciaOptimistaInterceptor());
        }
        else
        {
            opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        }
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
