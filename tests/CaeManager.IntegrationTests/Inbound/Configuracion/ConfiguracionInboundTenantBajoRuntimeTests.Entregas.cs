using CaeManager.Application.Common;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    private async Task<Guid> CrearGestorCaeAsync(Guid tenantId)
    {
        await using var propietario = Contexto(tenantId);
        var rol = await propietario.Roles.SingleAsync(r => r.Name == Roles.GestorCae);
        var id = IdentificadorEntidad.Nuevo();
        Cuenta(propietario, id, tenantId, rol.Id);
        await propietario.SaveChangesAsync();
        return id;
    }

    private static async Task<AvisoProgramadoInbound> ProgramarAsync(CaeManagerDbContext contexto, Guid gestorCae)
    {
        var (regla, grupo) = await PrepararAsync(contexto);
        regla.EditarMensaje(true, true, "Asunto", "Cuerpo");
        await contexto.SaveChangesAsync();
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
        aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.InicioSesion);
        contexto.Add(aviso);
        await contexto.SaveChangesAsync();
        return aviso;
    }

    [Fact]
    public async Task La_RLS_forzada_aisla_entregas_y_el_aviso_y_el_Gestor_CAE_deben_ser_del_mismo_Tenant_TCE()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        await using var y = Contexto(_tceY.Id, _usuarioY);
        var gestorX = await CrearGestorCaeAsync(_tceX.Id);
        var gestorY = await CrearGestorCaeAsync(_tceY.Id);
        var avisoX = await ProgramarAsync(x, gestorX);
        var avisoY = await ProgramarAsync(y, gestorY);
        (await y.EntregasAvisoInbound.IgnoreQueryFilters().Select(e => e.AvisoId).ToListAsync())
            .Should().Equal(avisoY.Id, avisoY.Id);
        (await x.EntregasAvisoInbound.IgnoreQueryFilters().Select(e => e.AvisoId).ToListAsync())
            .Should().Equal(avisoX.Id, avisoX.Id);
        (await y.Database.ExecuteSqlAsync($"""
            UPDATE "EntregasAvisoInbound" SET "Estado" = 'Entregado' WHERE "AvisoId" = {avisoX.Id}
            """)).Should().Be(0);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)).Options;
        await using var sinFirma = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = _tceX.Id });
        (await sinFirma.EntregasAvisoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT relrowsecurity AND relforcerowsecurity AND pg_catalog.row_security_active(oid) AS "Value"
            FROM pg_catalog.pg_class WHERE oid = 'public."EntregasAvisoInbound"'::regclass
            """).SingleAsync()).Should().BeTrue();

        async Task<PostgresException> RechazoAsync(Guid tenantId, Guid avisoId, Guid usuarioId) =>
            await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
                INSERT INTO "EntregasAvisoInbound" ("Id", "TenantId", "AvisoId", "UsuarioId", "Canal")
                VALUES ({IdentificadorEntidad.Nuevo()}, {tenantId}, {avisoId}, {usuarioId}, 'Correo')
                """));
        (await RechazoAsync(_tceY.Id, avisoY.Id, gestorY)).SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await RechazoAsync(_tceX.Id, avisoY.Id, gestorX)).ConstraintName.Should().Be("FK_EntregasAvisoInbound_Aviso");
        (await RechazoAsync(_tceX.Id, avisoX.Id, gestorY)).ConstraintName.Should().Be("TR_EntregasAvisoInbound_GestorCae");
        (await RechazoAsync(_tceX.Id, avisoX.Id, _usuarioX)).ConstraintName.Should().Be("TR_EntregasAvisoInbound_GestorCae");
        (await RechazoAsync(_tceX.Id, avisoX.Id, gestorX)).ConstraintName.Should().Be("UX_EntregasAvisoInbound_Destinatario");
    }

    [Fact]
    public async Task El_Tenant_TCE_ve_al_Gestor_CAE_del_Operador_CAE_externo_por_delegacion_pero_no_puede_asignarle_entregas()
    {
        var gestorY = await CrearGestorCaeAsync(_tceY.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        (await x.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == gestorY)).Should().BeFalse();

        await using (var propietario = Contexto(_tceY.Id))
        {
            var delegacion = new DelegacionTenant(_tceY.Id, _tceX.Id);
            propietario.DelegacionesTenant.Add(delegacion);
            propietario.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(delegacion.Id, gestorY, Roles.GestorCae));
            await propietario.SaveChangesAsync();
        }

        (await x.Database.SqlQuery<bool>($"""
            SELECT current_user = 'cae_app_runtime' AND public.app_ctx_tenant_id() = {_tceX.Id} AND EXISTS (
                SELECT 1 FROM public."AspNetUsers" u
                JOIN public."AspNetUserRoles" ur ON ur."UserId" = u."Id"
                JOIN public."AspNetRoles" r ON r."Id" = ur."RoleId"
                WHERE u."Id" = {gestorY} AND u."TenantId" = {_tceY.Id} AND r."Name" = {Roles.GestorCae}
            ) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            INSERT INTO "EntregasAvisoInbound" ("Id", "TenantId", "AvisoId", "UsuarioId", "Canal")
            VALUES ({IdentificadorEntidad.Nuevo()}, {_tceX.Id}, {aviso.Id}, {gestorY}, 'Correo')
            """));
        error.ConstraintName.Should().Be("TR_EntregasAvisoInbound_GestorCae");
    }

    [Fact]
    public async Task El_runtime_solo_inserta_el_destino_y_actualiza_el_resultado_y_los_demas_roles_no_tienen_acceso()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT current_user = 'cae_app_runtime' AND has_table_privilege(oid, 'SELECT')
                AND NOT has_table_privilege(oid, 'INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER, MAINTAIN')
                AND NOT has_any_column_privilege(oid, 'REFERENCES') AS "Value"
            FROM pg_catalog.pg_class WHERE oid = 'public."EntregasAvisoInbound"'::regclass
            """).SingleAsync()).Should().BeTrue();
        foreach (var privilegio in new[] { "INSERT", "UPDATE" })
        {
            var columnas = await x.Database.SqlQuery<string>($"""
                SELECT attname::text AS "Value" FROM pg_catalog.pg_attribute
                WHERE attrelid = 'public."EntregasAvisoInbound"'::regclass AND attnum > 0 AND NOT attisdropped
                    AND has_column_privilege(attrelid, attnum, {privilegio})
                """).ToListAsync();
            columnas.Should().BeEquivalentTo(privilegio == "INSERT"
                ? new[] { "Id", "TenantId", "AvisoId", "UsuarioId", "Canal" }
                : new[] { "Estado", "Intento", "FinalizadaEnUtc", "MotivoDescarte" });
        }
        foreach (var rol in new[] { "public", "cae_app_soporte", "cae_app_aprovisionamiento" })
        {
            (await x.Database.SqlQuery<bool>($"""
                SELECT has_any_column_privilege({rol}::name, oid, 'SELECT, INSERT, UPDATE, REFERENCES')
                    OR has_table_privilege({rol}::name, oid, 'DELETE, TRUNCATE, TRIGGER, MAINTAIN') AS "Value"
                FROM pg_catalog.pg_class WHERE oid = 'public."EntregasAvisoInbound"'::regclass
                """).SingleAsync()).Should().BeFalse(rol);
        }
        await using var propietario = await AbrirComoPropietarioAsync();
        (await ColumnaAsync(propietario, "cae_app_runtime", "GruposDestinoAvisoInbound", "UltimaPasadaCompletada")).Should().BeTrue();
        (await ColumnaAsync(propietario, "cae_app_runtime", "AvisosProgramados", "RevisionProgramada")).Should().BeFalse();
        (await ColumnaAsync(propietario, "cae_app_runtime", "AvisosProgramados", "MotivoDescarte")).Should().BeTrue();
    }

    [Fact]
    public async Task La_base_rechaza_el_alta_con_una_revision_obsoleta_de_una_regla_aun_activa()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        regla.EditarMensaje(true, true, "Cambio", "Cuerpo");
        await x.SaveChangesAsync();
        x.Add(aviso);
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => x.SaveChangesAsync());
        Assert.IsType<PostgresException>(error.InnerException).ConstraintName.Should().Be("TR_AvisosProgramados_Revision");
        (await x.AvisosProgramados.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_base_impide_borrar_o_retroceder_la_ultima_pasada(bool borrar)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (_, grupo) = await PrepararAsync(x);
        grupo.CompletarPasada(Dia);
        await x.SaveChangesAsync();
        DateOnly? anterior = borrar ? null : Dia.AddDays(-1);
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.GruposDestinoAvisoInbound
            .Where(g => g.Id == grupo.Id).ExecuteUpdateAsync(c => c.SetProperty(g => g.UltimaPasadaCompletada, anterior)));
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        (await x.GruposDestinoAvisoInbound.AsNoTracking().SingleAsync()).UltimaPasadaCompletada.Should().Be(Dia);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_baja_de_cuenta_o_rol_conserva_el_exito_y_solo_permite_descartar_lo_pendiente(bool borrarCuenta)
    {
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, gestorCae);
        var intento = aviso.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
        var correo = aviso.Entregas.Single(e => e.Canal == CanalAvisoInbound.Correo);
        var inicio = aviso.Entregas.Single(e => e.Canal == CanalAvisoInbound.InicioSesion);
        aviso.ConfirmarEntrega(correo.Id, intento, DateTime.UtcNow);
        await x.SaveChangesAsync();

        if (borrarCuenta)
            (await x.Users.Where(u => u.Id == gestorCae).ExecuteDeleteAsync()).Should().Be(1);
        else
            (await x.UserRoles.Where(r => r.UserId == gestorCae).ExecuteDeleteAsync()).Should().Be(1);
        (await x.Users.AnyAsync(u => u.Id == gestorCae)).Should().Be(!borrarCuenta);
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "EntregasAvisoInbound" SET "Estado" = 'Entregado', "Intento" = {intento},
                "FinalizadaEnUtc" = statement_timestamp() WHERE "Id" = {inicio.Id}
            """));
        error.ConstraintName.Should().Be("TR_EntregasAvisoInbound_GestorCae");
        aviso.DescartarEntrega(inicio.Id, intento, DateTime.UtcNow, MotivoDescarteAvisoInbound.DestinatarioNoVigente);
        await x.SaveChangesAsync();
        var final = await x.AvisosProgramados.AsNoTracking().Include(a => a.Entregas).SingleAsync();
        final.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        final.Entregas.Should().HaveCount(2).And.OnlyContain(e => e.UsuarioId == gestorCae);
        final.Entregas.Single(e => e.Id == correo.Id).Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        final.Entregas.Single(e => e.Id == inicio.Id).MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.DestinatarioNoVigente);
    }

    [Fact]
    public async Task El_recorrido_incluye_el_aviso_vacio_y_solo_este_admite_el_descarte_directo()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var conEntregas = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        var regla = await x.ReglasAvisoInbound.SingleAsync();
        var vacio = AvisoProgramadoInbound.Programar(conEntregas.GrupoDestinoId, regla, Guid.NewGuid(), Dia);
        x.Add(vacio);
        await x.SaveChangesAsync();
        var repo = new AvisosInboundRepository(x);
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow, 10)).Should().Contain(vacio.Id);
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Descartado', "MotivoDescarte" = 'SinDestinatarios'
            WHERE "Id" = {conEntregas.Id}
            """));
        error.ConstraintName.Should().Be("TR_AvisosProgramados_SinDestinatarios");
        vacio.DescartarSinDestinatarios();
        await x.SaveChangesAsync();
        var final = await x.AvisosProgramados.AsNoTracking().SingleAsync(a => a.Id == vacio.Id);
        final.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        final.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        final.Intentos.Should().Be(0);
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow, 10)).Should().Equal(conEntregas.Id);
    }

    [Fact]
    public async Task Dos_reservas_concurrentes_solo_conceden_un_intento()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        await using var y = Contexto(_tceX.Id, _usuarioX);
        var otro = (await new AvisosInboundRepository(y).ObtenerAvisoAsync(aviso.Id))!;
        aviso.Reservar(DateTime.UtcNow);
        otro.Reservar(DateTime.UtcNow);
        var reservas = await Task.WhenAll(GuardarReservaAsync(x), GuardarReservaAsync(y));
        reservas.Should().BeEquivalentTo(new[] { true, false });
        var actual = await x.AvisosProgramados.AsNoTracking().SingleAsync();
        actual.Intentos.Should().Be(1);
        actual.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);

        static async Task<bool> GuardarReservaAsync(CaeManagerDbContext contexto)
        {
            try
            {
                await contexto.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                return false;
            }
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Dos_resultados_parciales_simultaneos_cierran_el_aviso_en_el_mismo_intento(
        bool correoEntregado, bool inicioEntregado)
    {
        await using var a = Contexto(_tceX.Id, _usuarioX);
        await using var b = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(a, await CrearGestorCaeAsync(_tceX.Id));
        var intento = aviso.Reservar(DateTime.UtcNow);
        await a.SaveChangesAsync();
        var otro = (await new AvisosInboundRepository(b).ObtenerAvisoAsync(aviso.Id))!;
        Finalizar(aviso, CanalAvisoInbound.Correo, correoEntregado);
        Finalizar(otro, CanalAvisoInbound.InicioSesion, inicioEntregado);
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);
        otro.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);
        await GuardarConBarreraAsync(a, b, cambioDeRevision: false, segundoObsoleto: false);

        var repo = new AvisosInboundRepository(b);
        var final = (await repo.ObtenerAvisoAsync(aviso.Id))!;
        var huboExito = correoEntregado || inicioEntregado;
        final.Estado.Should().Be(huboExito ? EstadoEntregaAvisoInbound.Entregado : EstadoEntregaAvisoInbound.Descartado);
        final.MotivoDescarte.Should().Be(huboExito ? null : MotivoDescarteAvisoInbound.SinDestinatarios);
        final.EntregadoEnUtc.HasValue.Should().Be(huboExito);
        final.ReservadoEnUtc.Should().BeNull();
        final.Intentos.Should().Be(1);
        final.Entregas.Should().HaveCount(2).And.OnlyContain(e => e.Intento == 1);
        foreach (var entrega in final.Entregas)
        {
            var exito = entrega.Canal == CanalAvisoInbound.Correo ? correoEntregado : inicioEntregado;
            entrega.Estado.Should().Be(exito ? EstadoEntregaAvisoInbound.Entregado : EstadoEntregaAvisoInbound.Descartado);
        }
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow.AddHours(4), 10)).Should().BeEmpty();

        void Finalizar(AvisoProgramadoInbound actual, CanalAvisoInbound canal, bool exito)
        {
            var id = actual.Entregas.Single(e => e.Canal == canal).Id;
            if (exito)
                actual.ConfirmarEntrega(id, intento, DateTime.UtcNow);
            else
                actual.DescartarEntrega(id, intento, DateTime.UtcNow, MotivoDescarteAvisoInbound.DestinatarioNoVigente);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_invalidacion_simultanea_con_reserva_o_confirmacion_respeta_el_orden_de_escritura(
        bool confirmar, bool editarPrimero)
    {
        await using var reparto = Contexto(_tceX.Id, _usuarioX);
        await using var edicion = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(reparto, await CrearGestorCaeAsync(_tceX.Id));
        var regla = await edicion.ReglasAvisoInbound.SingleAsync();
        regla.EditarMensaje(true, false, "Cambio", "Cuerpo");
        var intento = aviso.Reservar(DateTime.UtcNow);
        var correo = aviso.Entregas.Single(e => e.Canal == CanalAvisoInbound.Correo);
        if (confirmar)
        {
            await reparto.SaveChangesAsync();
            aviso.ConfirmarEntrega(correo.Id, intento, DateTime.UtcNow);
        }

        if (editarPrimero)
            await GuardarConBarreraAsync(edicion, reparto, cambioDeRevision: true, segundoObsoleto: true);
        else
            await GuardarConBarreraAsync(reparto, edicion, cambioDeRevision: true, segundoObsoleto: false);

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var repo = new AvisosInboundRepository(lectura);
        var final = (await repo.ObtenerAvisoAsync(aviso.Id))!;
        final.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        final.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.RevisionCambiada);
        final.ReservadoEnUtc.Should().BeNull();
        final.Intentos.Should().Be(editarPrimero && !confirmar ? 0 : 1);
        final.Entregas.Should().HaveCount(2).And.OnlyContain(e => e.Intento == final.Intentos);
        foreach (var entrega in final.Entregas)
        {
            if (confirmar && !editarPrimero && entrega.Id == correo.Id)
                entrega.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
            else
                entrega.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.RevisionCambiada);
        }
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow.AddHours(4), 10)).Should().BeEmpty();
    }

    private static async Task GuardarConBarreraAsync(CaeManagerDbContext primero, CaeManagerDbContext segundo,
        bool cambioDeRevision, bool segundoObsoleto)
    {
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        await primero.SaveChangesAsync();
        await segundo.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)segundo.Database.GetDbConnection()).ProcessID;
        var escritura = segundo.SaveChangesAsync();
        // La barrera exige una espera real. Con edición debe ocurrir antes de bloquear filas.
        var bloqueado = false;
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!escritura.IsCompleted && !plazo.IsCancellationRequested)
        {
            bloqueado = await primero.Database.SqlQuery<bool>($"""
                SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid}))
                    AND (NOT {cambioDeRevision} OR EXISTS (
                        SELECT 1 FROM pg_locks WHERE pid = {pid} AND locktype = 'advisory' AND NOT granted)) AS "Value"
                """).SingleAsync();
            if (bloqueado) break;
            await Task.Delay(20);
        }
        await transaccion.CommitAsync();
        if (segundoObsoleto)
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => escritura);
        else
            await escritura;
        bloqueado.Should().BeTrue();
    }

    [Fact]
    public async Task La_recuperacion_a_las_tres_horas_preserva_el_exito_parcial_y_rechaza_el_intento_obsoleto()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        var primero = aviso.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
        var correo = aviso.Entregas.Single(e => e.Canal == CanalAvisoInbound.Correo);
        var inicio = aviso.Entregas.Single(e => e.Canal == CanalAvisoInbound.InicioSesion);
        aviso.ConfirmarEntrega(correo.Id, primero, DateTime.UtcNow);
        await x.SaveChangesAsync();
        var repo = new AvisosInboundRepository(x);
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow, 1)).Should().BeEmpty();
        await EnvejecerReservaAsync(aviso.Id);
        var caducada = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "EntregasAvisoInbound" SET "Estado" = 'Entregado', "Intento" = {primero},
                "FinalizadaEnUtc" = statement_timestamp() WHERE "Id" = {inicio.Id}
            """));
        caducada.ConstraintName.Should().Be("TR_EntregasAvisoInbound_Reserva");
        await using var y = Contexto(_tceX.Id, _usuarioX);
        var actual = (await new AvisosInboundRepository(y).ObtenerAvisoAsync(aviso.Id))!;
        var vence = actual.ReservadoEnUtc!.Value.AddHours(3);
        (await repo.ListarPendientesAsync(Dia, vence.AddTicks(-10), 1)).Should().BeEmpty();
        (await repo.ListarPendientesAsync(Dia, vence, 1)).Should().Equal(aviso.Id);
        actual.Entregas.Single(e => e.Id == correo.Id).Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        int segundo;
        await using (var transaccion = await y.Database.BeginTransactionAsync())
        {
            actual.LiberarTrasFallo(vence);
            await y.SaveChangesAsync();
            segundo = actual.Reservar(DateTime.UtcNow);
            await y.SaveChangesAsync();
            await transaccion.CommitAsync();
        }
        var obsoleto = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "EntregasAvisoInbound" SET "Estado" = 'Entregado', "Intento" = {primero},
                "FinalizadaEnUtc" = statement_timestamp() WHERE "Id" = {inicio.Id}
            """));
        obsoleto.ConstraintName.Should().Be("TR_EntregasAvisoInbound_Intento");
        aviso.ConfirmarEntrega(inicio.Id, primero, DateTime.UtcNow);
        await Assert.ThrowsAnyAsync<DbUpdateException>(() => x.SaveChangesAsync());
        actual.ConfirmarEntrega(inicio.Id, segundo, DateTime.UtcNow);
        await y.SaveChangesAsync();
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var final = (await new AvisosInboundRepository(lectura).ObtenerAvisoAsync(aviso.Id))!;
        final.Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
        final.Entregas.Single(e => e.Id == correo.Id).Intento.Should().Be(1);
        final.Entregas.Single(e => e.Id == inicio.Id).Intento.Should().Be(2);
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow, 1)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cambiar_el_canal_o_pausar_invalida_las_entregas_pendientes_y_conserva_los_exitos(bool canal)
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        var regla = await x.ReglasAvisoInbound.SingleAsync();
        var pendiente = AvisoProgramadoInbound.Programar(aviso.GrupoDestinoId, regla, Guid.NewGuid(), Dia);
        pendiente.AgregarEntrega(regla, aviso.Entregas.First().UsuarioId, CanalAvisoInbound.Correo);
        x.Add(pendiente);
        var intento = aviso.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
        aviso.ConfirmarEntrega(aviso.Entregas.First().Id, intento, DateTime.UtcNow);
        await x.SaveChangesAsync();
        if (canal)
            regla.EditarMensaje(true, false, "Cambio", "Cuerpo");
        else
            regla.CambiarEstado(false, Dia);
        await x.SaveChangesAsync();
        if (!canal)
        {
            regla.CambiarEstado(true, Dia);
            await x.SaveChangesAsync();
        }
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.AvisosProgramados.CountAsync(a => a.Estado == EstadoEntregaAvisoInbound.Descartado
            && a.MotivoDescarte == MotivoDescarteAvisoInbound.RevisionCambiada)).Should().Be(2);
        (await lectura.EntregasAvisoInbound.CountAsync(e => e.Estado == EstadoEntregaAvisoInbound.Entregado)).Should().Be(1);
        (await lectura.EntregasAvisoInbound.CountAsync(e => e.MotivoDescarte == MotivoDescarteAvisoInbound.RevisionCambiada))
            .Should().Be(2);
        (await new AvisosInboundRepository(lectura).ListarPendientesAsync(Dia, DateTime.UtcNow, 10)).Should().BeEmpty();
        aviso.ConfirmarEntrega(aviso.Entregas.Last().Id, intento, DateTime.UtcNow);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => x.SaveChangesAsync());
    }

    [Fact]
    public async Task El_cierre_prematuro_falla_y_un_grupo_sin_exitos_se_descarta()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var aviso = await ProgramarAsync(x, await CrearGestorCaeAsync(_tceX.Id));
        var intento = aviso.Reservar(DateTime.UtcNow);
        await x.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => x.Database.ExecuteSqlAsync($"""
            UPDATE "AvisosProgramados" SET "Estado" = 'Entregado', "ReservadoEnUtc" = NULL,
                "EntregadoEnUtc" = statement_timestamp() WHERE "Id" = {aviso.Id}
            """));
        error.ConstraintName.Should().Be("TR_AvisosProgramados_Cierre");
        foreach (var entrega in aviso.Entregas)
        {
            aviso.DescartarEntrega(entrega.Id, intento, DateTime.UtcNow, MotivoDescarteAvisoInbound.DestinatarioNoVigente);
            await x.SaveChangesAsync();
        }
        var actual = await x.AvisosProgramados.AsNoTracking().SingleAsync();
        actual.Estado.Should().Be(EstadoEntregaAvisoInbound.Descartado);
        actual.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        actual.EntregadoEnUtc.Should().BeNull();
    }

    [Fact]
    public async Task Las_altas_simultaneas_releen_el_grupo_y_el_aviso_ganadores_con_sus_entregas()
    {
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Dia, true);
        x.Add(regla);
        await x.SaveChangesAsync();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var a = Contexto(_tceX.Id, sistema: true);
        await using var b = Contexto(_tceX.Id, sistema: true);
        var primero = new AvisosInboundRepository(a);
        var segundo = new AvisosInboundRepository(b);
        var grupos = await Task.WhenAll(primero.ObtenerOCrearGrupoInternoAsync(), segundo.ObtenerOCrearGrupoInternoAsync());
        grupos[0].Id.Should().Be(grupos[1].Id);
        var hecho = Guid.NewGuid();
        AvisoProgramadoInbound Candidato()
        {
            var aviso = AvisoProgramadoInbound.Programar(grupos[0].Id, regla, hecho, Dia);
            aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
            return aviso;
        }

        var avisos = await Task.WhenAll(primero.ObtenerOCrearAvisoAsync(Candidato()), segundo.ObtenerOCrearAvisoAsync(Candidato()));
        avisos[0].Id.Should().Be(avisos[1].Id);
        avisos[0].Entregas.Single().Id.Should().Be(avisos[1].Entregas.Single().Id);
        grupos[0].CompletarPasada(Dia);
        await a.SaveChangesAsync();
        (await segundo.ObtenerGrupoInternoAsync())!.UltimaPasadaCompletada.Should().Be(Dia);
        (await b.EntregasAvisoInbound.CountAsync()).Should().Be(1);
        b.ChangeTracker.HasChanges().Should().BeFalse();
    }

    [Fact]
    public async Task El_recorrido_acota_por_dia_y_desempata_por_identificador()
    {
        await using var x = Contexto(_tceX.Id, _usuarioX);
        var (regla, grupo) = await PrepararAsync(x);
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        foreach (var dia in new[] { Dia.AddDays(1), Dia, Dia, Dia.AddDays(2) })
        {
            var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), dia);
            aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
            x.Add(aviso);
        }
        await x.SaveChangesAsync();
        var repo = new AvisosInboundRepository(x);
        var esperados = await x.AvisosProgramados.Where(a => a.DiaPrevisto == Dia).OrderBy(a => a.Id).Select(a => a.Id).ToListAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => repo.ListarPendientesAsync(Dia, DateTime.UnixEpoch.ToLocalTime(), 1));
        (await repo.ListarPendientesAsync(Dia, DateTime.UtcNow, 10)).Should().Equal(esperados);
        (await repo.ListarPendientesAsync(Dia.AddDays(1), DateTime.UtcNow, 1)).Should().Equal(esperados[0]);
        foreach (var limite in new[] { 0, 101 })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ListarPendientesAsync(Dia, DateTime.UtcNow, limite));
    }

    [Fact]
    public async Task Down_restaura_el_esquema_anterior_Up_admite_el_alta_anterior_y_Down_no_pierde_entregas_ajenas()
    {
        var migracion = new AnadeEntregasAvisosInternosInbound();
        await MigrarAsync(migracion.DownOperations);
        await using var x = Contexto(_tceX.Id, _usuarioX);
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('public."EntregasAvisoInbound"') IS NULL AND NOT EXISTS (
                SELECT FROM information_schema.columns WHERE table_schema = 'public'
                AND ((table_name = 'GruposDestinoAvisoInbound' AND column_name IN
                    ('UltimaPasadaCompletada', 'PrimeraPasadaIntentada', 'HuellaReglasCompletadas'))
                    OR (table_name = 'AvisosProgramados' AND column_name IN
                    ('RevisionProgramada', 'MotivoDescarte', 'PautaProgramada', 'CentrosOrigen'))))
                AS "Value"
            """).SingleAsync()).Should().BeTrue();
        await MigrarAsync(migracion.UpOperations);
        (await x.Database.SqlQueryRaw<bool>("""
            SELECT NOT EXISTS (
                SELECT 1 FROM pg_catalog.pg_constraint
                WHERE (conrelid = 'public."AspNetUsers"'::regclass AND conname = 'AK_AspNetUsers_TenantId_Id')
                    OR (conrelid = 'public."EntregasAvisoInbound"'::regclass AND confrelid = 'public."AspNetUsers"'::regclass)
            ) AS "Value"
            """).SingleAsync()).Should().BeTrue();
        var (regla, grupo) = await PrepararAsync(x);
        var id = IdentificadorEntidad.Nuevo();
        await x.Database.ExecuteSqlAsync($"""
            INSERT INTO "AvisosProgramados" ("Id", "TenantId", "ReglaId", "GrupoDestinoId", "HechoId",
                "DiaPrevisto", "Estado", "Intentos")
            VALUES ({id}, {_tceX.Id}, {regla.Id}, {grupo.Id}, {Guid.NewGuid()}, {Dia}, 'Pendiente', 0)
            """);
        (await x.AvisosProgramados.SingleAsync()).RevisionProgramada.Should().BeNull();
        (await new AvisosInboundRepository(x).ListarPendientesAsync(Dia, DateTime.UtcNow, 10)).Should().BeEmpty();
        var gestorCae = await CrearGestorCaeAsync(_tceX.Id);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Dia);
        aviso.AgregarEntrega(regla, gestorCae, CanalAvisoInbound.Correo);
        x.Add(aviso);
        await x.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => MigrarAsync(migracion.DownOperations));
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        (await x.EntregasAvisoInbound.SingleAsync()).AvisoId.Should().Be(aviso.Id);
    }
}
