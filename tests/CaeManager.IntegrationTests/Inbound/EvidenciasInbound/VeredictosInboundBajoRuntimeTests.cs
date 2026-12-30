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
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.EvidenciasInbound;

/// <summary>
/// El veredicto previo a la copia (B-22) bajo <c>cae_app_runtime</c> con contexto firmado: RLS forzada con una política,
/// privilegios tal como los dejan las migraciones, el disparador
/// <c>TR_VeredictosInbound_SoloAvanza</c> (nace en ventana, lo registra y lo deshace el usuario del contexto, una sola
/// transición, cada guarda con su propio error), los CHECK de la ventana, del rechazo y de cada estado, y el Down.
/// El Tenant TCE es el Tenant propietario del veredicto; el otro
/// Tenant no lo ve ni lo cambia.
/// </summary>
public partial class VeredictosInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE");
    private readonly Tenant _otro = new("Otro Tenant TCE");
    private readonly Guid _gestora = Guid.NewGuid();
    private readonly Guid _otroGestor = Guid.NewGuid();
    private readonly Guid _usuarioOtroTenant = Guid.NewGuid();
    private Guid _contrato;
    private Guid _tipo;
    private List<string> _privilegiosMigrados = [];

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
        // Estas pruebas miden la transición de los veredictos y citan originales ficticios. Que una aceptación exija un original
        // legible lo prueba EvidenciasInboundBajoRuntimeTests; aquí, en la base propia, se retira ese disparador.
        await contexto.Database.ExecuteSqlRawAsync(
            """ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER enlazar_evidencia_anterior""");

        _privilegiosMigrados = await PrivilegiosAsync();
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
    public void El_runtime_solo_escribe_alta_transicion_y_ausencia_y_Soporte_TALVEG_lee_sin_sello()
    {
        string[] lecturaSoporte =
        [
            "Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "HuellaOriginalSha256",
            "TipoDocumentoId", "Tipo", "Via", "CausaRechazo", "MotivoRechazo", "FechaEmisionVista", "FechaVencimientoVista",
            "RegistradoPorUsuarioId", "RegistradoEnUtc", "EfectivoDesdeUtc", "Estado", "DeshechoEnUtc", "MaterializadoEnUtc",
            "DescartadoEnUtc", "EvidenciaId", "OriginalFaltaDesdeUtc"
        ];
        string[] runtime =
        [
            "cae_app_runtime:SELECT", "cae_app_runtime:INSERT", "cae_app_runtime:UPDATE:OriginalFaltaDesdeUtc",
            "cae_app_runtime:UPDATE:Estado", "cae_app_runtime:UPDATE:DeshechoEnUtc", "cae_app_runtime:UPDATE:MaterializadoEnUtc",
            "cae_app_runtime:UPDATE:DescartadoEnUtc", "cae_app_runtime:UPDATE:EvidenciaId"
        ];
        _privilegiosMigrados.Should().BeEquivalentTo(runtime.Concat(lecturaSoporte.Select(c => "cae_app_soporte:SELECT:" + c)));
    }

    [Fact]
    public async Task El_alta_exige_un_sello_hexadecimal_o_nulo_y_una_ausencia_nula()
    {
        await using var app = Contexto(_tce.Id, _gestora);
        Task<int> Insertar(string sello, bool conAusencia) => app.Database.ExecuteSqlAsync($"""
            INSERT INTO public."VeredictosInbound"
                ("Id","TenantId","ContratoAccesoId","TenantOrigenId","DocumentoOrigenId","TipoDocumentoId",
                 "Tipo","Via","FechaEmisionVista","RegistradoPorUsuarioId","RegistradoEnUtc","EfectivoDesdeUtc","Estado",
                 "SelloAutorSha256","OriginalFaltaDesdeUtc")
            VALUES (gen_random_uuid(),{_tce.Id},{_contrato},{_otro.Id},gen_random_uuid(),{_tipo},
                    'Validado','Manual',{DiaDeNegocio.Hoy()},{_gestora},now(),now()+interval '10 seconds','EnVentana',
                    {sello},CASE WHEN {conAusencia} THEN now() END)
            """);
        var formato = () => Insertar(new string('F', 64), false);
        (await formato.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("CK_VeredictosInbound_SelloAutor");
        var ausencia = () => Insertar(new string('a', 64), true);
        (await ausencia.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_NaceSinAusencia");
        (await Insertar(new string('a', 64), false)).Should().Be(1);
    }

    [Fact]
    public async Task Solo_se_marca_la_ausencia_tras_la_ventana_y_con_el_reloj_de_la_base()
    {
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var id = await RegistrarAsync(_gestora, momento: reloj.AhoraUtc);
        await using var app = Contexto(_tce.Id, _gestora);
        Task<int> Marcar(DateTime? marca) => app.Database.ExecuteSqlAsync(
            $"""UPDATE "VeredictosInbound" SET "OriginalFaltaDesdeUtc" = {marca} WHERE "Id" = {id}""");

        var anticipada = () => Marcar(reloj.AhoraUtc);
        (await anticipada.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Ausencia");
        await reloj.AvanzarAsync(TimeSpan.FromSeconds(11));
        foreach (var dias in new[] { -1, 1 })
        {
            var invalida = () => Marcar(reloj.AhoraUtc.AddDays(dias));
            (await invalida.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Ausencia");
        }
        (await Marcar(reloj.AhoraUtc.AddYears(1000))).Should().Be(1);
        await reloj.AvanzarAsync(TimeSpan.FromSeconds(1));
        (await Marcar(reloj.AhoraUtc.AddYears(1000))).Should().Be(1);
        (await Marcar(reloj.AhoraUtc)).Should().Be(1);
        (await Marcar(null)).Should().Be(1);
        var cambiarSello = () => app.Database.ExecuteSqlAsync(
            $"""UPDATE "VeredictosInbound" SET "SelloAutorSha256" = repeat('a',64) WHERE "Id" = {id}""");
        (await cambiarSello.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    private async Task<List<string>> PrivilegiosAsync()
    {
        await using var contexto = Contexto(_tce.Id);
        return await contexto.Database.SqlQueryRaw<string>("""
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
    }

    [Fact]
    public async Task La_gestora_lo_registra_y_lo_deshace_dentro_de_la_ventana()
    {
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var id = await RegistrarAsync(_gestora, momento: reloj.AhoraUtc);

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Deshacer(_gestora, reloj.AhoraUtc);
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

        (await deshacer.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Autor");
    }

    [Fact]
    public async Task Un_veredicto_manual_a_nombre_de_otro_usuario_no_se_registra()
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        tce.VeredictosInbound.Add(VeredictoInbound.Validar(Objeto(), ViaVeredictoInbound.Manual, _otroGestor, DateTime.UtcNow));

        var excepcion = ErrorDePostgres((await tce.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_Autor");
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
        // El plazo sigue abierto, pero la hora declarada queda fuera de la tolerancia de 5 s.
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var id = await RegistrarAsync(_gestora, momento: reloj.AhoraUtc, validar: true);
        await using var tce = Contexto(_tce.Id, _gestora);
        var falsificada = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" - interval '1 hour' WHERE "Id" = {id}""");

        var excepcion = (await falsificada.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_HoraDeshacer");
    }

    [Theory]
    [InlineData(null, "No se lee la fecha.")]
    [InlineData("Ilegible", "\t\t")]
    [InlineData("Ilegible", " \n ")]
    [InlineData("Ilegible", "\u00a0\u2007\u202f")]
    public async Task Un_rechazo_sin_causa_o_con_un_motivo_solo_de_espacios_en_blanco_no_se_registra(string? causa, string motivo)
    {
        // Mata: un CHECK con la causa en un IN sin IS NOT NULL (NULL deja el IN en UNKNOWN y se acepta) o un btrim que solo
        // quita espacios.
        await using var tce = Contexto(_tce.Id, _gestora);
        var ahora = DateTime.UtcNow;

        var insertar = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "VeredictosInbound"
                ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "Tipo", "Via", "CausaRechazo",
                 "MotivoRechazo", "FechaEmisionVista", "RegistradoPorUsuarioId", "RegistradoEnUtc", "EfectivoDesdeUtc", "Estado")
            VALUES ({Guid.NewGuid()}, {_tce.Id}, {_contrato}, {_otro.Id}, {Guid.NewGuid()}, {_tipo}, 'Rechazado', 'Manual', {causa},
                    {motivo}, DATE '2026-01-01', {_gestora}, {ahora}, {ahora + VeredictoInbound.VentanaDeshacer}, 'EnVentana')
            """);

        var excepcion = (await insertar.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("CK_VeredictosInbound_Rechazo");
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
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_HoraRegistro");
    }

    [Fact]
    public async Task Un_veredicto_en_lote_a_nombre_de_otro_usuario_no_se_registra()
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        tce.VeredictosInbound.Add(VeredictoInbound.Validar(Objeto(), ViaVeredictoInbound.Lote, _otroGestor, DateTime.UtcNow));

        var excepcion = ErrorDePostgres((await tce.Invoking(c => c.SaveChangesAsync()).Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_Autor");
    }

    [Fact]
    public async Task Sin_usuario_en_el_contexto_firmado_ni_se_registra_ni_se_deshace()
    {
        // Mata: cambiar app_ctx_usuario_id() por algo que no falle cerrado con NULL (un COALESCE, un = en vez de IS DISTINCT FROM).
        var id = await RegistrarAsync(_gestora);
        await using var sinUsuario = Contexto(_tce.Id, _gestora, new CurrentUserServiceFalso(null, Roles.GestorCae, tenantOrigenId: _tce.Id));

        var insertar = () => InsertarAsync(sinUsuario, _tce.Id, _gestora, DateTime.UtcNow, TimeSpan.FromSeconds(10));
        (await insertar.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Autor");
        var deshacer = () => sinUsuario.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = "RegistradoEnUtc" WHERE "Id" = {id}""");
        (await deshacer.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Autor");
    }

    [Fact]
    public async Task No_se_materializa_antes_de_que_acabe_la_ventana_segun_el_reloj_de_la_base()
    {
        // Mata: materializar o descartar en ventana, que quitaría a la gestora su Deshacer. La hora es la de ahora, así que
        // solo puede fallar la guarda de la ventana.
        var documento = Guid.NewGuid();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var id = await RegistrarAsync(_gestora, documento, reloj.AhoraUtc, validar: true);
        var evidencia = await EvidenciaAsync(documento, reloj.AhoraUtc);
        await using var tce = Contexto(_tce.Id, _gestora);

        var pronto = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = {reloj.AhoraUtc}, "EvidenciaId" = {evidencia} WHERE "Id" = {id}""");
        var excepcion = (await pronto.Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_MaterializarEnVentana");

        var descartar = () => tce.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Descartado', "DescartadoEnUtc" = {reloj.AhoraUtc} WHERE "Id" = {id}""");
        (await descartar.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_DescartarEnVentana");
    }

    [Fact]
    public async Task Pasada_la_ventana_un_veredicto_sin_efectos_se_descarta_y_libera_su_par()
    {
        // Mata: un veredicto que ya no puede materializarse se queda en ventana para siempre y bloquea su par.
        var documento = Guid.NewGuid();
        var id = await RegistrarAsync(_gestora, documento, validar: true);
        var evidencia = await EvidenciaAsync(documento);
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            // Mata: descartar con una hora que no es la de ahora (la guarda de la ventana ya pasa).
            var conOtraHora = () => tce.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Descartado', "DescartadoEnUtc" = TIMESTAMPTZ '9999-12-31 00:00:00+00' WHERE "Id" = {id}""");
            (await conOtraHora.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_HoraDescartar");

            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Descartar(DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        await using (var otroTenant = Contexto(_otro.Id, _usuarioOtroTenant))
        {
            // El otro Tenant no ve el veredicto descartado ni lo toca.
            (await otroTenant.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = clock_timestamp(), "EvidenciaId" = {evidencia} WHERE "Id" = {id}"""))
                .Should().Be(0);
        }

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            // Mata: que Descartado no sea terminal (con la ventana pasada y la hora de ahora, solo falla la guarda del terminal).
            var materializar = () => tce.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = clock_timestamp(), "DescartadoEnUtc" = NULL, "EvidenciaId" = {evidencia} WHERE "Id" = {id}""");
            (await materializar.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_Terminal");
        }

        await RegistrarAsync(_gestora, documento);
        await using var lectura = Contexto(_tce.Id, _gestora);
        (await lectura.VeredictosInbound.SingleAsync(v => v.Id == id)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
    }

    [Fact]
    public async Task Pasada_la_ventana_no_se_deshace_se_materializa_con_la_evidencia_de_su_par_y_ya_no_cambia()
    {
        var documento = Guid.NewGuid();
        var id = await RegistrarAsync(_gestora, documento, validar: true);
        var deOtroPar = await EvidenciaAsync(Guid.NewGuid());

        // La ventana real: el reloj que cuenta es el de la base.
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        // La que dejaría la materialización: nace pasada la ventana y dice lo mismo que el veredicto.
        var propia = await EvidenciaDelVeredictoAsync(documento, _gestora);

        await using (var tarde = Contexto(_tce.Id, _gestora))
        {
            // Mata: deshacer pasada la ventana. La hora es la de ahora, así que solo puede fallar la guarda del plazo.
            var deshacer = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = clock_timestamp() WHERE "Id" = {id}""");
            var excepcion = (await deshacer.Should().ThrowAsync<PostgresException>()).Which;
            excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            excepcion.ConstraintName.Should().Be("TR_VeredictosInbound_PlazoDeshacer");
            // El error real del disparador es el que Deshacer traduce a plazo pasado (por el nombre de su restricción).
            CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.VeredictoInboundErrores
                .EsFueraDeVentana(new DbUpdateException("deshacer", excepcion)).Should().BeTrue();

            // Mata: materializar con la evidencia de otro par (contrato, Documento original) del mismo Tenant. La guarda de la
            // evidencia coherente lo rechaza antes que la FK, que sigue como segunda barrera (VeredictosInboundEsquemaTests).
            var conOtra = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = clock_timestamp(), "EvidenciaId" = {deOtroPar} WHERE "Id" = {id}""");
            (await conOtra.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_EvidenciaCoherente");

            // Mata: materializar con una hora inventada, que la Auditoría registraría como cierta.
            var conOtraHora = () => tarde.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "VeredictosInbound" SET "Estado" = 'Materializado', "MaterializadoEnUtc" = TIMESTAMPTZ '9999-12-31 00:00:00+00', "EvidenciaId" = {propia} WHERE "Id" = {id}""");
            (await conOtraHora.Should().ThrowAsync<PostgresException>()).Which.ConstraintName.Should().Be("TR_VeredictosInbound_HoraMaterializar");
        }

        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == id);
            veredicto.Materializar(propia, DateTime.UtcNow);
            await tce.SaveChangesAsync();
        }

        await using var otraVez = Contexto(_tce.Id, _gestora);
        var revertir = () => otraVez.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "VeredictosInbound" SET "Estado" = 'Deshecho', "DeshechoEnUtc" = clock_timestamp(), "MaterializadoEnUtc" = NULL, "EvidenciaId" = NULL WHERE "Id" = {id}""");
        var terminal = (await revertir.Should().ThrowAsync<PostgresException>()).Which;
        terminal.ConstraintName.Should().Be("TR_VeredictosInbound_Terminal");
        CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound.VeredictoInboundErrores
            .EsFueraDeVentana(new DbUpdateException("deshacer", terminal)).Should().BeTrue();
    }

    [Fact]
    public async Task Una_evidencia_del_mismo_par_con_otra_revision_no_materializa_el_veredicto()
    {
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var objeto = Objeto() with { Revision = new(FallosValidacionInbound.FirmaOSello, false) };
        await using var tce = Contexto(_tce.Id, _gestora);
        var veredicto = VeredictoInbound.Validar(objeto, ViaVeredictoInbound.Manual, _gestora, reloj.AhoraUtc);
        tce.VeredictosInbound.Add(veredicto);
        await tce.SaveChangesAsync();
        await reloj.AvanzarAsync(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        var evidencia = await EvidenciaDelVeredictoAsync(objeto.DocumentoOrigenId, _gestora, reloj.AhoraUtc);
        veredicto.Materializar(evidencia, reloj.AhoraUtc);
        var guardar = () => tce.SaveChangesAsync();
        var error = ErrorDePostgres((await guardar.Should().ThrowAsync<DbUpdateException>()).Which);
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        error.MessageText.Should().Be("La evidencia debe conservar la revisión del veredicto");
    }

    [Fact]
    public async Task Solo_se_materializa_con_una_evidencia_que_dice_lo_mismo_que_el_veredicto()
    {
        // La base no decide la autoridad de quien materializa (eso es de Application), pero sí que la evidencia enlazada sea la
        // que deja este veredicto. Cada caso cambia un solo dato respecto de la coherente; la hora es la de ahora y la ventana ya
        // pasó, así que solo puede fallar la guarda de la evidencia coherente.
        var (antes, deOtraGestora, otraHuella, otroVencimiento, otroSentido, otroMotivo, rechazoCoherente) =
            (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (validadaDespues, eliminada) = (Guid.NewGuid(), Guid.NewGuid());
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        var veredictos = new Dictionary<Guid, Guid>
        {
            [antes] = await RegistrarAsync(_gestora, antes, reloj.AhoraUtc, validar: true),
            [validadaDespues] = await RegistrarAsync(_gestora, validadaDespues, reloj.AhoraUtc, validar: true),
            [eliminada] = await RegistrarAsync(_gestora, eliminada, reloj.AhoraUtc, validar: true),
            [deOtraGestora] = await RegistrarAsync(_gestora, deOtraGestora, reloj.AhoraUtc, validar: true),
            [otraHuella] = await RegistrarAsync(_gestora, otraHuella, reloj.AhoraUtc, validar: true),
            [otroVencimiento] = await RegistrarAsync(_gestora, otroVencimiento, reloj.AhoraUtc, validar: true),
            [otroSentido] = await RegistrarAsync(_gestora, otroSentido, reloj.AhoraUtc, validar: true),
            [otroMotivo] = await RegistrarAsync(_gestora, otroMotivo, reloj.AhoraUtc),
            [rechazoCoherente] = await RegistrarAsync(_gestora, rechazoCoherente, reloj.AhoraUtc),
        };
        // Mata: admitir una evidencia que ya existía antes de que acabara la ventana (no la dejó este veredicto).
        var evidencias = new Dictionary<Guid, Guid>
        {
            [antes] = await EvidenciaDelVeredictoAsync(antes, _gestora, reloj.AhoraUtc),
            [validadaDespues] = await EvidenciaDelVeredictoAsync(validadaDespues, _gestora, reloj.AhoraUtc),
        };

        await reloj.AvanzarAsync(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        // Mata: comparar la fecha de validación, que runtime puede reescribir, en vez del alta. La evidencia nació antes de que
        // acabara la ventana; su fecha de validación, reescrita ahora por runtime con su UPDATE por columnas, ya es posterior.
        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            (await tce.Database.ExecuteSqlInterpolatedAsync(
                    $"""UPDATE "EvidenciasInbound" SET "ValidadaEnUtc" = {reloj.AhoraUtc} WHERE "Id" = {evidencias[validadaDespues]}"""))
                .Should().Be(1);
        }

        // Mata: quitar la exclusión de las eliminadas. Creada pasada la ventana y coherente en todo lo demás.
        evidencias[eliminada] = await EvidenciaDelVeredictoAsync(eliminada, _gestora, reloj.AhoraUtc, eliminada: true);

        // Mata: quitar la comparación del autor. Creada pasada la ventana, con la misma huella y las mismas fechas, por otra
        // Gestora CAE del mismo Tenant.
        evidencias[deOtraGestora] = await EvidenciaDelVeredictoAsync(deOtraGestora, _otroGestor, reloj.AhoraUtc);
        // Mata: quitar la comparación de la huella o la del vencimiento.
        evidencias[otraHuella] = await EvidenciaDelVeredictoAsync(otraHuella, _gestora, reloj.AhoraUtc, huella: new string('a', 64));
        evidencias[otroVencimiento] = await EvidenciaDelVeredictoAsync(otroVencimiento, _gestora, reloj.AhoraUtc, vencimiento: new DateOnly(2028, 1, 1));
        // Mata: quitar la comparación del sentido (un Validar materializado con una evidencia rechazada) o la del motivo.
        evidencias[otroSentido] = await EvidenciaDelVeredictoAsync(otroSentido, _gestora, reloj.AhoraUtc, rechazo: "No se lee la fecha.");
        evidencias[otroMotivo] = await EvidenciaDelVeredictoAsync(otroMotivo, _gestora, reloj.AhoraUtc, rechazo: "Otro motivo.");
        evidencias[rechazoCoherente] = await EvidenciaDelVeredictoAsync(rechazoCoherente, _gestora, reloj.AhoraUtc, rechazo: "No se lee la fecha.");

        foreach (var documento in new[] { antes, validadaDespues, eliminada, deOtraGestora, otraHuella, otroVencimiento, otroSentido, otroMotivo })
        {
            await using var tce = Contexto(_tce.Id, _gestora);
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == veredictos[documento]);
            veredicto.Materializar(evidencias[documento], reloj.AhoraUtc);
            var guardar = () => tce.SaveChangesAsync();
            var error = ErrorDePostgres((await guardar.Should().ThrowAsync<DbUpdateException>()).Which);
            error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
            error.ConstraintName.Should().Be("TR_VeredictosInbound_EvidenciaCoherente");
        }

        // Control: el mismo camino con la evidencia coherente sí materializa (un rechazo, con su causa, su motivo y su autor).
        await using (var tce = Contexto(_tce.Id, _gestora))
        {
            var veredicto = await tce.VeredictosInbound.SingleAsync(v => v.Id == veredictos[rechazoCoherente]);
            veredicto.Materializar(evidencias[rechazoCoherente], reloj.AhoraUtc);
            await tce.SaveChangesAsync();
        }

        await using var lectura = Contexto(_tce.Id, _gestora);
        (await lectura.VeredictosInbound.Where(v => veredictos.Values.Contains(v.Id) && v.Estado == EstadoVeredictoInbound.Materializado)
                .Select(v => v.Id).ToListAsync())
            .Should().Equal(veredictos[rechazoCoherente]);
    }

    [Fact]
    public async Task Ni_el_propietario_inserta_un_veredicto_fuera_de_su_ventana_ni_cambia_lo_decidido()
    {
        // Como propietario, con UPDATE de tabla, para llegar a las guardas que runtime no alcanza por privilegio.
        // Mata: quitar NaceEnVentana (entraría un Materializado que nunca tuvo Deshacer) o romper la cadena de OR de
        // Congelado (cambiar el Tenant propietario o el tipo de lo decidido).
        var id = await RegistrarAsync(_gestora);
        await using var propietario = new NpgsqlConnection(_cadena);
        await propietario.OpenAsync();

        var ahora = DateTime.UtcNow;
        await using var insertar = new NpgsqlCommand(
            """
            INSERT INTO "VeredictosInbound"
                ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TipoDocumentoId", "Tipo", "Via",
                 "FechaEmisionVista", "RegistradoPorUsuarioId", "RegistradoEnUtc", "EfectivoDesdeUtc", "Estado", "DeshechoEnUtc")
            VALUES (@id, @tenant, @contrato, @origen, @documento, @tipo, 'Validado', 'Manual',
                    DATE '2026-01-01', @usuario, @ahora, @efectivo, 'Deshecho', @ahora)
            """, propietario);
        insertar.Parameters.AddWithValue("id", Guid.NewGuid());
        insertar.Parameters.AddWithValue("tenant", _tce.Id);
        insertar.Parameters.AddWithValue("contrato", _contrato);
        insertar.Parameters.AddWithValue("origen", _otro.Id);
        insertar.Parameters.AddWithValue("documento", Guid.NewGuid());
        insertar.Parameters.AddWithValue("tipo", _tipo);
        insertar.Parameters.AddWithValue("usuario", _gestora);
        insertar.Parameters.AddWithValue("ahora", ahora);
        insertar.Parameters.AddWithValue("efectivo", ahora + VeredictoInbound.VentanaDeshacer);
        (await insertar.Invoking(c => c.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.ConstraintName.Should().Be("TR_VeredictosInbound_NaceEnVentana");

        foreach (var cambio in new[] { "\"Tipo\" = 'Validado', \"CausaRechazo\" = NULL, \"MotivoRechazo\" = NULL",
                     $"\"TenantId\" = '{_otro.Id}'", "\"SelloAutorSha256\" = repeat('a', 64)" })
        {
            await using var cambiar = new NpgsqlCommand($"UPDATE \"VeredictosInbound\" SET {cambio} WHERE \"Id\" = @id", propietario);
            cambiar.Parameters.AddWithValue("id", id);
            (await cambiar.Invoking(c => c.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>(cambio))
                .Which.ConstraintName.Should().Be("TR_VeredictosInbound_Congelado", cambio);
        }
    }

    [Fact]
    public async Task El_Down_sin_veredictos_pasa_y_con_uno_se_niega_sin_dejar_nada_a_medias()
    {
        (await EjecutarDownAsync()).Should().BeNull("sin veredictos el Down pasa (y se deshace con su transacción)");

        var id = await RegistrarAsync(_gestora);
        var fallo = await EjecutarDownAsync();
        fallo.Should().NotBeNull("con un veredicto el Down se niega");
        fallo!.SqlState.Should().Be(PostgresErrorCodes.RaiseException);
        fallo.MessageText.Should().Contain("hay veredictos", "se niega por el veredicto y no por el rol, que sí evita la RLS");

        await using var lectura = Contexto(_tce.Id, _gestora);
        (await lectura.VeredictosInbound.AnyAsync(v => v.Id == id)).Should().BeTrue("el rollback conserva el veredicto");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task El_Down_fuera_de_READ_COMMITTED_responde_25000_antes_de_mirar_los_veredictos(System.Data.IsolationLevel aislamiento)
    {
        var fallo = await EjecutarDownAsync(aislamiento);

        fallo.Should().NotBeNull("con una instantánea fijada el EXISTS no vería un veredicto confirmado antes del candado");
        fallo!.SqlState.Should().Be("25000");
        (await EjecutarDownAsync()).Should().BeNull("control: sin veredictos y en READ COMMITTED el mismo Down pasa");
    }

    // El SQL que EF genera para el Down, en una transacción que se deshace siempre, como propietario. Devuelve el fallo, o null
    // si pasó entero (y entonces comprueba que quitó la tabla y la función del disparador).
    private async Task<PostgresException?> EjecutarDownAsync(System.Data.IsolationLevel aislamiento = System.Data.IsolationLevel.ReadCommitted)
    {
        await using var contexto = Contexto(_tce.Id);
        var comandos = contexto.GetService<IMigrationsSqlGenerator>()
            .Generate(new AnadeVeredictosInbound().DownOperations, contexto.Model);
        comandos.Should().HaveCountGreaterThanOrEqualTo(3, "control: la guarda, el disparador y el borrado");
        comandos.Should().OnlyContain(c => !c.TransactionSuppressed,
            "el migrador ejecuta el Down en una sola transacción solo si ningún comando la suprime");
        await contexto.Database.OpenConnectionAsync();
        await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
        // B-23 referencia la clave alternativa que retira este Down. En el control positivo
        // se revierte primero esa dependencia dentro de la misma transacción desechable.
        // En los demás aislamientos debe fallar la guarda de veredictos, nunca la de B-23.
        if (aislamiento == System.Data.IsolationLevel.ReadCommitted)
        {
            var previos = contexto.GetService<IMigrationsSqlGenerator>()
                .Generate(new RevalidacionPorRequisitoInbound().DownOperations, contexto.Model);
            previos.Should().OnlyContain(c => !c.TransactionSuppressed);
            foreach (var previo in previos)
                await contexto.Database.ExecuteSqlRawAsync(previo.CommandText);
        }
        try
        {
            foreach (var comando in comandos)
                await contexto.Database.ExecuteSqlRawAsync(comando.CommandText);
            (await contexto.Database.SqlQueryRaw<string>("""
                SELECT (to_regclass('public."VeredictosInbound"') IS NULL)::text || '|' ||
                       (to_regprocedure('public.veredicto_inbound_solo_avanza()') IS NULL)::text AS "Value"
                """).ToListAsync()).Single().Should().Be("true|true", "el Down que pasa quita la tabla y la función");
            return null;
        }
        catch (PostgresException fallo)
        {
            return fallo;
        }
        finally
        {
            await transaccion.RollbackAsync();
        }
    }

    private VeredictoInbound.Objeto Objeto(Guid? documento = null) =>
        new(_contrato, _otro.Id, documento ?? Guid.NewGuid(), new string('b', 64), _tipo, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));

    private async Task<Guid> RegistrarAsync(Guid usuario, Guid? documento = null, DateTime? momento = null, bool validar = false)
    {
        await using var tce = Contexto(_tce.Id, usuario);
        var veredicto = validar
            ? VeredictoInbound.Validar(Objeto(documento), ViaVeredictoInbound.Manual, usuario, momento ?? DateTime.UtcNow)
            : VeredictoInbound.Rechazar(Objeto(documento), ViaVeredictoInbound.Manual,
                CausaRechazoEvidenciaInbound.Ilegible, "No se lee la fecha.", usuario, momento ?? DateTime.UtcNow);
        tce.VeredictosInbound.Add(veredicto);
        await tce.SaveChangesAsync();
        return veredicto.Id;
    }

    private async Task<Guid> EvidenciaAsync(Guid documento, DateTime? momento = null)
    {
        await using var tce = Contexto(_tce.Id, _gestora);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato, _otro.Id, documento, _contrato) { Revision = Objeto(documento).Revision }, _tipo,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista", "B10380194"), new DateOnly(2026, 1, 1), null,
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{_tce.Id:N}/evidencia.pdf", new string('a', EvidenciaInbound.LongitudHuellaSha256)),
            _gestora, momento ?? DateTime.UtcNow);
        tce.EvidenciasInbound.Add(evidencia);
        await tce.SaveChangesAsync();
        return evidencia.Id;
    }

    // La evidencia que dejaría la materialización del veredicto de RegistrarAsync (mismo par, Tenant de origen, tipo, huella
    // y fechas, a nombre de su autor y con la hora de ahora), salvo lo que cambie la prueba. Con rechazo, Rechazada con la
    // causa de RegistrarAsync y ese motivo.
    private async Task<Guid> EvidenciaDelVeredictoAsync(Guid documento, Guid autor, DateTime? momento = null,
        string? huella = null, DateOnly? vencimiento = null, string? rechazo = null, bool eliminada = false)
    {
        var objeto = Objeto(documento);
        await using var tce = Contexto(_tce.Id, autor);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(_contrato, objeto.TenantOrigenId, documento, _contrato) { Revision = objeto.Revision }, objeto.TipoDocumentoId,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista", "B10380194"), objeto.FechaEmision, vencimiento ?? objeto.FechaVencimiento,
            soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{_tce.Id:N}/evidencia.pdf", huella ?? objeto.HuellaOriginalSha256!),
            autor, momento ?? DateTime.UtcNow);
        if (rechazo is not null)
            evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, rechazo, autor, momento ?? DateTime.UtcNow);
        // Runtime no tiene UPDATE de "EstaEliminado": una eliminada solo puede nacer así.
        if (eliminada)
            evidencia.MarcarComoEliminado(autor);
        tce.EvidenciasInbound.Add(evidencia);
        // El disparador compara el alta de la evidencia, incluso si después se reescribe la fecha de validación.
        if (momento.HasValue)
            tce.Entry(evidencia).Property(e => e.CreadoEnUtc).CurrentValue = momento.Value;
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
