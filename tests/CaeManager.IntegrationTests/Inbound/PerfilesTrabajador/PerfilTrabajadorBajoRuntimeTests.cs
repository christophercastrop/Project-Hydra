using System.Data.Common;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.IntegrationTests.Operaciones;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.PerfilesTrabajador;

public class PerfilTrabajadorBajoRuntimeTests : IAsyncLifetime
{
    private const string Convenio = "01234567890123";
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tec = new("Tenant TEC");
    private readonly Tenant _otro = new("Otro Tenant");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtro = Guid.NewGuid();
    private Guid _trabajador;

    public async Task InitializeAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        await contexto.Database.MigrateAsync();
        contexto.Tenants.AddRange(_tec, _otro);

        var administrador = await contexto.Roles.Where(r => r.Name == Roles.Administrador).Select(r => r.Id).SingleAsync();
        Cuenta(contexto, _usuarioTec, _tec.Id, administrador);
        Cuenta(contexto, _usuarioOtro, _otro.Id, administrador);
        var empresa = new Empresa("Empresa contratista", "B10380194");
        contexto.Empresas.Add(empresa);
        var actividadRetirada = new ActividadCatalogo("actividad-retirada", "Actividad retirada");
        actividadRetirada.Retirar();
        contexto.CatalogoActividades.AddRange(new ActividadCatalogo("soldadura", "Soldadura"), actividadRetirada);
        var retirado = RiesgoCatalogo.Nuevo("riesgo-retirado", "Riesgo retirado");
        retirado.Retirar();
        contexto.CatalogoRiesgos.AddRange(RiesgoCatalogo.Nuevo("polvo", "Polvo"), retirado);
        await contexto.SaveChangesAsync();

        var trabajador = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "12345678Z");
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
        _trabajador = trabajador.Id;
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Simular_perfiles_con_el_catalogo_firmado_resuelve_los_mismos_ids_sin_leer_el_perfil_ajeno()
    {
        var puesto = PuestoCatalogo.Nuevo("soldador-prueba", "Soldador");
        await using (var semilla = Contexto(_tec.Id))
        {
            semilla.CatalogoPuestos.Add(puesto);
            await semilla.SaveChangesAsync();
        }

        var contrato = Guid.NewGuid();
        var dia = DiaDeNegocio.Hoy();
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        await using var tce = Contexto(_otro.Id, _usuarioOtro);
        var declarada = await new PrepararPerfilParaSimulacion(tec).DesdeTecAsync(_otro.Id, contrato, _tec.Id,
            _trabajador, new(dia, puesto.Codigo, ["soldadura"], ["polvo"], Guid.NewGuid()), dia, default);
        var preparar = new PrepararPerfilParaSimulacion(tce);
        var leida = await preparar.DesdeTceAsync(_otro.Id, contrato, _tec.Id, _trabajador,
            new(_trabajador, puesto.Codigo, ["soldadura"], ["polvo"]), default);
        leida.Perfil.Should().NotBeNull().And.BeEquivalentTo(declarada.Perfil);
        leida.Perfil!.PuestoId.Should().Be(puesto.Id);
        var incompleta = await preparar.DesdeTceAsync(_otro.Id, contrato, _tec.Id, _trabajador,
            new(_trabajador, "sin-catalogar", ["actividad-retirada"], ["riesgo-retirado"]), default);
        incompleta.Perfil.Should().BeNull();
        incompleta.Incidencias.Select(i => i.Problema).Should().Equal(ProblemaReferenciaPerfil.Ausente,
            ProblemaReferenciaPerfil.Retirada, ProblemaReferenciaPerfil.Retirada);
    }

    [Fact]
    public async Task La_tabla_habilita_y_fuerza_RLS_con_USING_y_WITH_CHECK()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT c.relrowsecurity, c.relforcerowsecurity, p.polname, p.polqual IS NOT NULL, p.polwithcheck IS NOT NULL
            FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.oid = 'public."PerfilesTrabajador"'::regclass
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
        await using var contexto = Contexto(_tec.Id);
        var privilegios = await contexto.Database.SqlQueryRaw<string>(ConsultaPrivilegios).ToListAsync();

        privilegios.Should().BeEquivalentTo(
            "cae_app_runtime:SELECT", "cae_app_runtime:INSERT", "cae_app_runtime:DELETE", "cae_app_soporte:SELECT",
            "cae_app_runtime:UPDATE:CodigoConvenio", "cae_app_runtime:UPDATE:CodigoPuesto",
            "cae_app_runtime:UPDATE:CodigosActividades", "cae_app_runtime:UPDATE:CodigosRiesgos", "cae_app_runtime:UPDATE:Version");
    }

    [Fact]
    public async Task El_otro_Tenant_no_lee_ni_actualiza_el_perfil_ni_inserta_en_el_Tenant_TEC()
    {
        var perfil = await GuardarPerfilAsync();
        await using var otro = Contexto(_otro.Id, _usuarioOtro);

        (await otro.PerfilesTrabajador.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await new PerfilTrabajadorRepository(otro).ObtenerDosUltimasAsync(_trabajador, CancellationToken.None))
            .Should().BeEmpty();
        (await otro.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "PerfilesTrabajador" SET "CodigoPuesto" = 'soldador' WHERE "Id" = {perfil}"""))
            .Should().Be(0);
        (await FluentActions.Awaiting(() => InsertarAsync(otro, _tec.Id, Convenio)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var propio = await tec.PerfilesTrabajador.IgnoreQueryFilters().SingleAsync();
        (await new PerfilTrabajadorRepository(tec).ObtenerDosUltimasAsync(_trabajador, CancellationToken.None))
            .Should().ContainSingle().Which.Version.Should().Be(propio.Version);
        propio.Id.Should().Be(perfil);
        propio.CodigoPuesto.Should().Be("montador");
    }

    [Fact]
    public async Task Una_fila_del_otro_Tenant_no_puede_apuntar_al_Trabajador_del_Tenant_TEC()
    {
        await using var otro = Contexto(_otro.Id, _usuarioOtro);

        (await FluentActions.Awaiting(() => InsertarAsync(otro, _otro.Id, Convenio)).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task El_perfil_restringe_el_borrado_fisico_del_Trabajador()
    {
        await GuardarPerfilAsync();
        await using var contexto = Contexto(_tec.Id);

        var borrar = () => contexto.Trabajadores.Where(t => t.Id == _trabajador).ExecuteDeleteAsync();
        var excepcion = (await borrar.Should().ThrowAsync<PostgresException>()).Which;

        // ON DELETE RESTRICT se comprueba al momento y PostgreSQL lo señala como restrict_violation (23001), no como 23503.
        excepcion.SqlState.Should().Be(PostgresErrorCodes.RestrictViolation);
        excepcion.ConstraintName.Should().Be("FK_PerfilesTrabajador_Trabajadores_TenantId_TrabajadorId");
    }

    [Fact]
    public async Task La_base_admite_una_sola_version_por_Trabajador_y_dia_y_un_alta_sin_dia_vale_desde_hoy()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);

        // Alta de la ranura anterior del relevo: omite la columna y se permite empezar hoy.
        var diaAntesDelAlta = DiaDeNegocio.Hoy();
        await InsertarAsync(tec, _tec.Id, Convenio);
        (await tec.PerfilesTrabajador.AsNoTracking().SingleAsync()).VigenteDesde.Should()
            .BeOnOrAfter(diaAntesDelAlta).And.BeOnOrBefore(DiaDeNegocio.Hoy());

        // La clave se comprueba en un día futuro, donde el disparador de vigencia permite insertar una sucesora.
        var futuro = DiaDeNegocio.Hoy().AddDays(3);
        await GuardarVersionAsync(futuro, "soldador");
        tec.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(_trabajador, "gruista", [], [], Convenio, futuro));
        var duplicada = (await FluentActions.Awaiting(() => tec.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>()).Which;
        ErrorDePostgres(duplicada).SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task La_base_no_deja_cambiar_una_version_ya_empezada_y_si_la_de_manana()
    {
        // D-1 en la base: la ranura anterior del relevo actualiza la fila en sitio; si es la vigente, se para.
        await GuardarPerfilAsync();
        await using (var cambio = Contexto(_tec.Id, _usuarioTec))
        {
            var hoy = await cambio.PerfilesTrabajador.AsNoTracking().SingleAsync();
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "soldador", Version = hoy.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var deHoy = DiaDeNegocio.Hoy();
        var excepcion = ErrorDePostgres((await FluentActions.Awaiting(() => tec.PerfilesTrabajador
                .Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde == deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "gruista")))
            .Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_PerfilesTrabajador_VersionEmpezadaNoCambia");

        (await tec.PerfilesTrabajador.Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde > deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "gruista")))
            .Should().Be(1, "la de mañana aún no ha empezado");
        (await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).Select(p => p.CodigoPuesto).ToListAsync())
            .Should().Equal("montador", "gruista");
    }

    [Theory]
    [InlineData("0123456789012")]
    [InlineData("0123456789012A")]
    [InlineData("")]
    public async Task El_CHECK_rechaza_un_convenio_invalido_al_escribir_sin_el_dominio(string codigo)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);

        var excepcion = (await FluentActions.Awaiting(() => InsertarAsync(tec, _tec.Id, codigo))
            .Should().ThrowAsync<PostgresException>()).Which;
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("CK_PerfilesTrabajador_CodigoConvenio");
    }

    [Theory]
    [InlineData("actividad-retirada")]
    [InlineData("actividad-inexistente")]
    public async Task El_Command_rechaza_actividades_retiradas_o_ausentes_del_catalogo_global(string actividad)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var resultado = await Handler(tec).Handle(Solicitud() with { CodigosActividades = [actividad] }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.ActividadNoActiva);
        (await tec.PerfilesTrabajador.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_disparador_rechaza_insertar_o_actualizar_el_perfil_de_un_Trabajador_anonimizado(bool actualizar)
    {
        // El UPDATE va sobre la versión de mañana, que el disparador de D-1 deja cambiar: así solo puede pararlo el de anonimización.
        var deHoy = DiaDeNegocio.Hoy();
        if (actualizar)
        {
            await GuardarPerfilAsync();
            await using var cambio = Contexto(_tec.Id, _usuarioTec);
            var vigente = await cambio.PerfilesTrabajador.AsNoTracking().SingleAsync();
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "electricista", Version = vigente.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using var tec = Contexto(_tec.Id, _usuarioTec);

        Func<Task<int>> escribir = actualizar
            ? () => tec.PerfilesTrabajador.Where(p => p.TrabajadorId == _trabajador && p.VigenteDesde > deHoy)
                .ExecuteUpdateAsync(p => p.SetProperty(perfil => perfil.CodigoPuesto, "soldador"))
            : () => InsertarAsync(tec, _tec.Id, Convenio);

        await using (var siembra = Contexto(_tec.Id))
        {
            await using var anonimizar = await siembra.Database.BeginTransactionAsync();
            await AnonimizarTrabajadorAsync(siembra);

            // El bloqueo se comprueba antes del commit con un tiempo de espera acotado por PostgreSQL.
            await using (var intento = await tec.Database.BeginTransactionAsync())
            {
                await tec.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '300ms'");
                var espera = ErrorDePostgres((await escribir.Should().ThrowAsync<Exception>()).Which);
                espera.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
                await intento.RollbackAsync();
            }

            await anonimizar.CommitAsync();
        }

        var excepcion = ErrorDePostgres((await escribir.Should().ThrowAsync<Exception>()).Which);
        excepcion.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        excepcion.ConstraintName.Should().Be("TR_PerfilesTrabajador_TrabajadorNoAnonimizado");
    }

    // ExecuteUpdateAsync envuelve el error de PostgreSQL en una InvalidOperationException; el INSERT lo lanza tal cual.
    private static PostgresException ErrorDePostgres(Exception excepcion)
    {
        for (var actual = excepcion; actual is not null; actual = actual.InnerException)
        {
            if (actual is PostgresException postgres)
                return postgres;
        }

        throw new InvalidOperationException("Se esperaba un error de PostgreSQL", excepcion);
    }

    [Fact]
    public async Task El_repositorio_excluye_al_Trabajador_anonimizado_aunque_siga_visible_en_su_Tenant()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var repositorio = new PerfilTrabajadorRepository(tec);
        (await repositorio.ExisteTrabajadorDelTenantAsync(_trabajador, CancellationToken.None)).Should().BeTrue();

        await using (var siembra = Contexto(_tec.Id))
            await AnonimizarTrabajadorAsync(siembra);

        (await tec.Trabajadores.AnyAsync(t => t.Id == _trabajador && t.AnonimizadoEnUtc != null)).Should().BeTrue();
        (await repositorio.ExisteTrabajadorDelTenantAsync(_trabajador, CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("riesgo-retirado")]
    [InlineData("riesgo-inexistente")]
    public async Task El_Command_rechaza_riesgos_retirados_o_ausentes_del_catalogo_global(string riesgo)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var resultado = await Handler(tec).Handle(Solicitud() with { CodigosRiesgos = [riesgo] }, CancellationToken.None);

        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.RiesgoNoActivo);
        (await tec.PerfilesTrabajador.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Aplicacion_deja_auditoria_de_alta_y_edicion_en_el_Tenant_propietario_con_el_actor_real()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var repositorio = new RepositorioConDiaObservado(tec);
        var primera = await Handler(tec, repositorio).Handle(Solicitud(), CancellationToken.None);
        primera.EsExitoso.Should().BeTrue();
        var vigente = primera.Valor;
        var deHoy = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync();
        deHoy.VigenteDesde.Should().Be(repositorio.Dia, "la primera declaración vale desde hoy");

        // Primer cambio: alta de la versión de mañana. Segundo, el mismo día: la sustituye (Modificado).
        var alta = await Handler(tec, repositorio).Handle(Solicitud() with { Version = deHoy.Version, CodigoPuesto = "electricista" }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        var perfil = alta.Valor;
        perfil.Should().NotBe(vigente);
        var anterior = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == perfil);
        anterior.VigenteDesde.Should().Be(repositorio.Dia.AddDays(1));
        var resultado = await Handler(tec, repositorio).Handle(Solicitud() with
        {
            Version = anterior.Version,
            CodigoPuesto = "soldador",
        }, CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(perfil);
        var guardado = await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == perfil);
        guardado.VigenteDesde.Should().Be(repositorio.Dia.AddDays(1));
        guardado.Version.Should().NotBe(anterior.Version);
        guardado.CodigoPuesto.Should().Be("soldador");
        guardado.CodigoConvenio.Should().Be(Convenio);
        (await new PerfilTrabajadorRepository(tec).ObtenerDosUltimasAsync(_trabajador, CancellationToken.None))
            .Select(p => p.Version).Should().Equal(guardado.Version, deHoy.Version);
        guardado.CodigosActividades.Should().Equal("soldadura");
        guardado.CodigosRiesgos.Should().Equal("polvo");
        // Entity.Equals solo compara la identidad: por miembros se ven también el contenido y el token.
        (await tec.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == vigente)).Should().BeEquivalentTo(deHoy,
            opciones => opciones.ComparingByMembers<PerfilTrabajador>(), "D-1: la versión vigente hoy no cambia");

        var registros = await tec.RegistrosAuditoria.Where(r => r.EntidadId == perfil).ToListAsync();
        registros.Select(r => r.Accion).Should().BeEquivalentTo(["Creado", "Modificado"]);
        foreach (var registro in registros)
        {
            registro.EntidadTipo.Should().Be(nameof(PerfilTrabajador));
            registro.TenantId.Should().Be(_tec.Id);
            registro.ActorRealUsuarioId.Should().Be(_usuarioTec);
            using var datos = JsonDocument.Parse(registro.DatosDespues!);
            datos.RootElement.GetProperty("CodigoPuesto").GetString().Should().Be("***");
            if (registro.Accion == "Creado")
            {
                foreach (var propiedad in new[] { "CodigoConvenio", "CodigosActividades", "CodigosRiesgos" })
                    datos.RootElement.GetProperty(propiedad).GetString().Should().Be("***");
            }
        }
    }

    [Fact]
    public async Task Dos_declaraciones_del_mismo_Trabajador_se_serializan_y_la_segunda_relee_la_ultima_version()
    {
        // Revisión Codex de la #383, media 3. Sin el cerrojo, la segunda no esperaría a la primera (aún no ha escrito nada): leería
        // la versión de hoy y decidiría con ese estado. Con él, espera y relee la versión futura que confirmó la primera.
        await GuardarPerfilAsync();
        Guid version;
        await using (var leer = Contexto(_tec.Id, _usuarioTec))
            version = (await leer.PerfilesTrabajador.AsNoTracking().SingleAsync()).Version;

        await using var primera = Contexto(_tec.Id, _usuarioTec);
        await using var transaccion = await primera.Database.BeginTransactionAsync();
        var repositorio = new PerfilTrabajadorRepository(primera);
        var hoy = await repositorio.BloquearYObtenerHoyAsync(_trabajador, CancellationToken.None);
        var pid = ((NpgsqlConnection)primera.Database.GetDbConnection()).ProcessID;

        await using var segunda = Contexto(_tec.Id, _usuarioTec);
        var declaracion = Handler(segunda).Handle(Solicitud() with { CodigoPuesto = "electricista", Version = version }, CancellationToken.None);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, declaracion,
            "la segunda declaración tiene que esperar al cerrojo de la primera antes de leer la última versión");

        var ultima = (await repositorio.ObtenerUltimaAsync(_trabajador, CancellationToken.None))!;
        // El disparador consulta el reloj real después de la espera por el cerrojo.
        repositorio.Agregar(PerfilTrabajador.Declarar(ultima.TrabajadorId, "soldador", ["soldadura"], ["polvo"], Convenio, hoy!.Value.AddDays(2)));
        await primera.SaveChangesAsync();
        await transaccion.CommitAsync();

        (await declaracion).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto,
            "relee con el cerrojo la versión que confirmó la primera, y su token ya no es el que se editaba");
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        (await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).Select(p => p.CodigoPuesto).ToListAsync())
            .Should().Equal("montador", "soldador");
    }

    [Fact]
    public async Task El_cerrojo_exige_una_transaccion()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        await FluentActions.Awaiting(() => new PerfilTrabajadorRepository(tec).BloquearYObtenerHoyAsync(_trabajador, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Un_commit_confirmado_sin_respuesta_devuelve_la_misma_version(bool cambio, bool sustitucion)
    {
        var solicitud = Solicitud() with { CodigoPuesto = "gruista" };
        if (cambio)
        {
            var vigente = await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(-2), "montador");
            var ultima = sustitucion ? await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(2), "soldador") : vigente;
            solicitud = solicitud with { Version = ultima.Version };
        }

        var fallo = new PerderRespuestaDelCommit(solicitud.CodigoPuesto);
        await using var tec = Contexto(_tec.Id, _usuarioTec, fallo, reintentar: true);
        var resultado = await Handler(tec).Handle(solicitud, CancellationToken.None);

        fallo.VersionConfirmada.Should().NotBeNull("se perdió una respuesta después del COMMIT real");
        var confirmada = fallo.VersionConfirmada!.Value;
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Should().Be(confirmada.Id);
        var versiones = await tec.PerfilesTrabajador.AsNoTracking().ToListAsync();
        versiones.Should().HaveCount(cambio ? 2 : 1);
        versiones.Should().ContainSingle(p => p.Id == confirmada.Id && p.Version == confirmada.Version);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Un_commit_confirmado_sin_respuesta_no_pisa_la_declaracion_que_otro_confirma_antes_del_reintento(bool conVersionFutura)
    {
        // Revisión Codex de la #383: las tres solicitudes llevan Version vacía, así que ningún token protege a la tercera.
        var deHoy = await GuardarPerfilAsync();
        // Sin sucesora, la segunda da de alta la versión de mañana. Con sucesora, la sustituye.
        var futura = conVersionFutura ? await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(2), "soldador") : null;
        PerfilTrabajador? tercera = null;
        var fallo = new PerderRespuestaDelCommit("gruista", async () =>
        {
            await using var otra = Contexto(_tec.Id, _usuarioTec);
            var sustituida = await Handler(otra).Handle(Solicitud() with { CodigoPuesto = "electricista" }, CancellationToken.None);
            sustituida.EsExitoso.Should().BeTrue();
            tercera = await otra.PerfilesTrabajador.AsNoTracking().SingleAsync(p => p.Id == sustituida.Valor);
        });
        await using var tec = Contexto(_tec.Id, _usuarioTec, fallo, reintentar: true);

        var resultado = await Handler(tec).Handle(Solicitud() with { CodigoPuesto = "gruista" }, CancellationToken.None);

        fallo.VersionConfirmada.Should().NotBeNull("control: la segunda confirmó y perdió la respuesta");
        tercera.Should().NotBeNull("control: la tercera confirmó antes del reintento");
        if (futura is not null)
            fallo.VersionConfirmada!.Value.Id.Should().Be(futura.Id);
        else
            fallo.VersionConfirmada!.Value.Id.Should().NotBe(deHoy);
        tercera!.Id.Should().Be(fallo.VersionConfirmada!.Value.Id, "control: sustituyó en el sitio la versión futura que confirmó la segunda");
        tercera.Version.Should().NotBe(fallo.VersionConfirmada.Value.Version);
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        var versiones = await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).ToListAsync();
        versiones.Select(p => p.Id).Should().Equal(deHoy, tercera.Id);
        versiones[1].Should().BeEquivalentTo(tercera, opciones => opciones.ComparingByMembers<PerfilTrabajador>(),
            "la tercera declaración conserva su contenido y su token");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Un_commit_que_no_llego_a_confirmar_se_vuelve_a_aplicar_en_el_reintento(bool cambio, bool sustitucion)
    {
        // Mata: reconocer siempre la escritura como propia en el reintento, que respondería éxito sin nada guardado.
        var solicitud = Solicitud() with { CodigoPuesto = "gruista" };
        PerfilTrabajador? futura = null;
        if (cambio)
        {
            var vigente = await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(-2), "montador");
            if (sustitucion)
                futura = await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(2), "soldador");
            solicitud = solicitud with { Version = (futura ?? vigente).Version };
        }

        var fallo = new FallarAntesDelCommit();
        await using var tec = Contexto(_tec.Id, _usuarioTec, fallo, reintentar: true);
        var resultado = await Handler(tec).Handle(solicitud, CancellationToken.None);

        fallo.Intentos.Should().Be(2, "control: el primer COMMIT no llegó a la base y la operación se repitió");
        resultado.EsExitoso.Should().BeTrue();
        if (futura is not null)
            resultado.Valor.Should().Be(futura.Id, "sustituye la versión futura en el sitio");
        var versiones = await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).ToListAsync();
        versiones.Should().HaveCount(cambio ? 2 : 1);
        versiones[^1].Id.Should().Be(resultado.Valor);
        versiones[^1].CodigoPuesto.Should().Be("gruista");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_Command_espera_al_Trabajador_antes_de_tocar_sus_versiones_y_revalida_su_disponibilidad(bool purgar)
    {
        await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(-2), "montador");
        var futura = await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(2), "soldador");
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        Task<Result<Guid>> declaracion;

        await using (var retencion = Contexto(_tec.Id))
        {
            await using var transaccion = await retencion.Database.BeginTransactionAsync();
            if (purgar)
                await AnonimizarTrabajadorAsync(retencion);
            else
            {
                var trabajador = await retencion.Trabajadores.SingleAsync(t => t.Id == _trabajador);
                trabajador.MarcarComoEliminado(_usuarioTec);
                await retencion.SaveChangesAsync();
            }

            var pid = ((NpgsqlConnection)retencion.Database.GetDbConnection()).ProcessID;
            declaracion = Handler(tec).Handle(
                Solicitud() with { CodigoPuesto = "gruista", Version = futura.Version }, CancellationToken.None);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, declaracion,
                "la declaración tiene que esperar al bloqueo del Trabajador");

            if (purgar)
            {
                // La declaración no debe haber bloqueado la versión futura antes de esperar al Trabajador.
                await retencion.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '1s'");
                await new SolicitudPurgaRepository(retencion).BorrarPerfilesTrabajadorAsync(_tec.Id, [_trabajador], CancellationToken.None);
            }
            await transaccion.CommitAsync();
        }

        (await declaracion).Error.Should().Be(DeclararPerfilTrabajadorErrores.TrabajadorNoEncontrado);
        string[] puestosEsperados = purgar ? [] : ["montador", "soldador"];
        (await tec.PerfilesTrabajador.AsNoTracking().OrderBy(p => p.VigenteDesde).Select(p => p.CodigoPuesto).ToListAsync())
            .Should().Equal(puestosEsperados);
    }

    [Fact]
    public async Task Si_cambia_el_dia_antes_del_insert_de_la_sucesora_el_Command_devuelve_conflicto()
    {
        var vigente = await GuardarVersionAsync(DiaDeNegocio.Hoy().AddDays(-2), "montador");
        var ayer = new LeerDiaAnteriorAlDelDisparador();
        await using var tec = Contexto(_tec.Id, _usuarioTec, ayer);

        var resultado = await Handler(tec).Handle(
            Solicitud() with { CodigoPuesto = "soldador", Version = vigente.Version }, CancellationToken.None);

        ayer.Lecturas.Should().Be(1, "el comando calculó la sucesora con el día anterior al de la base");
        resultado.Error.Should().Be(DeclararPerfilTrabajadorErrores.Conflicto);
        (await tec.PerfilesTrabajador.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(vigente,
            opciones => opciones.ComparingByMembers<PerfilTrabajador>());
    }

    [Fact]
    public async Task La_persistencia_traduce_por_nombre_los_dos_disparadores_del_perfil()
    {
        // Revisión Codex de la #383, media 4: el handler responde conflicto o no encontrado a partir de este motivo.
        await GuardarPerfilAsync();
        var deHoy = DiaDeNegocio.Hoy();
        var futura = await GuardarVersionAsync(deHoy.AddDays(2), "electricista");
        await using (var cambio = Contexto(_tec.Id, _usuarioTec))
        {
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "soldador", Version = futura.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }

        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            var empezada = await tec.PerfilesTrabajador.SingleAsync(p => p.VigenteDesde <= deHoy);
            tec.Entry(empezada).Property(p => p.CodigoPuesto).CurrentValue = "gruista";
            (await FluentActions.Awaiting(() => tec.SaveChangesAsync()).Should().ThrowAsync<PerfilTrabajadorRechazadoPorLaBaseException>())
                .Which.Motivo.Should().Be(MotivoRechazoPerfilTrabajador.VersionEmpezada);
        }

        await using (var siembra = Contexto(_tec.Id))
            await AnonimizarTrabajadorAsync(siembra);

        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            var pendiente = await tec.PerfilesTrabajador.SingleAsync(p => p.VigenteDesde > deHoy);
            tec.Entry(pendiente).Property(p => p.CodigoPuesto).CurrentValue = "gruista";
            (await FluentActions.Awaiting(() => tec.SaveChangesAsync()).Should().ThrowAsync<PerfilTrabajadorRechazadoPorLaBaseException>())
                .Which.Motivo.Should().Be(MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado, "la sustitución");
        }

        await using (var tec = Contexto(_tec.Id, _usuarioTec))
        {
            tec.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(_trabajador, "montador", [], [], Convenio, deHoy.AddDays(5)));
            (await FluentActions.Awaiting(() => tec.SaveChangesAsync()).Should().ThrowAsync<PerfilTrabajadorRechazadoPorLaBaseException>())
                .Which.Motivo.Should().Be(MotivoRechazoPerfilTrabajador.TrabajadorAnonimizado, "el alta");
        }
    }

    [Fact]
    public async Task Up_Down_Up_conserva_un_perfil_existente()
    {
        // Revisión Codex de la #383, baja 6: sin el DropColumn, el segundo Up fallaría al añadir una columna que ya existe.
        await GuardarPerfilAsync();
        await using var propietario = Contexto(_tec.Id);
        var migracion = new AnadeVigenciaPerfilTrabajador();

        await EjecutarOperacionesAsync(propietario, migracion.DownOperations);
        (await ColumnaVigenteDesdeAsync()).Should().BeFalse("el Down quita la columna");
        (await PerfilesAsync()).Should().Be(1);

        var antes = DiaDeNegocio.Hoy();
        await EjecutarOperacionesAsync(propietario, migracion.UpOperations);
        var despues = DiaDeNegocio.Hoy();
        (await ColumnaVigenteDesdeAsync()).Should().BeTrue();
        (await PerfilesAsync()).Should().Be(1);
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        (await tec.PerfilesTrabajador.AsNoTracking().SingleAsync()).VigenteDesde.Should().BeOnOrAfter(antes).And.BeOnOrBefore(despues,
            "el perfil existente vuelve a valer desde el día de la migración, también si la medianoche cae mientras corre");
    }

    [Fact]
    public async Task El_Down_con_dos_versiones_falla_sin_tocar_datos_funciones_ni_privilegios()
    {
        await GuardarPerfilAsync();
        await using (var cambio = Contexto(_tec.Id, _usuarioTec))
        {
            var vigente = await cambio.PerfilesTrabajador.AsNoTracking().SingleAsync();
            (await Handler(cambio).Handle(Solicitud() with { CodigoPuesto = "soldador", Version = vigente.Version }, CancellationToken.None))
                .EsExitoso.Should().BeTrue();
        }
        var antes = await EstadoDelEsquemaAsync();
        var filas = await FilasCompletasAsync();
        filas.Should().HaveCount(2, "el Down debe intentar restaurar la clave única con dos versiones del Trabajador");

        await using var propietario = Contexto(_tec.Id);
        var migracion = new AnadeVigenciaPerfilTrabajador();
        (await FluentActions.Awaiting(() => EjecutarOperacionesAsync(propietario, migracion.DownOperations))
                .Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.UniqueViolation);

        (await EstadoDelEsquemaAsync()).Should().BeEquivalentTo(antes, "la transacción de la migración deshace también lo que el Down ya había hecho");
        (await FilasCompletasAsync()).Should().Equal(filas, "el Down conserva todas las columnas de cada versión");
    }

    private static async Task EjecutarOperacionesAsync(CaeManagerDbContext propietario, IReadOnlyList<MigrationOperation> operaciones)
    {
        // El proveedor traduce el DDL de índices y columna y conserva el orden de las SqlOperation.
        var comandos = propietario.GetService<IMigrationsSqlGenerator>().Generate(operaciones);
        comandos.Should().OnlyContain(comando => !comando.TransactionSuppressed, "cada paso se ejecuta en una transacción");

        await using var transaccion = await propietario.Database.BeginTransactionAsync();
        var conexion = (NpgsqlConnection)propietario.Database.GetDbConnection();
        var transaccionPostgres = (NpgsqlTransaction)transaccion.GetDbTransaction();
        foreach (var comando in comandos)
        {
            await using var orden = new NpgsqlCommand(comando.CommandText, conexion, transaccionPostgres);
            await orden.ExecuteNonQueryAsync();
        }
        await transaccion.CommitAsync();
    }

    private const string ConsultaPrivilegios = """
        SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type
               || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END AS "Value"
          FROM pg_class c CROSS JOIN LATERAL aclexplode(c.relacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
         WHERE c.oid = 'public."PerfilesTrabajador"'::regclass AND a.grantee <> c.relowner
        UNION ALL
        SELECT COALESCE(r.rolname, 'PUBLIC') || ':' || a.privilege_type || ':' || att.attname
               || CASE WHEN a.is_grantable THEN ':GRANT' ELSE '' END
          FROM pg_attribute att JOIN pg_class c ON c.oid = att.attrelid
               CROSS JOIN LATERAL aclexplode(att.attacl) a LEFT JOIN pg_roles r ON r.oid = a.grantee
         WHERE att.attrelid = 'public."PerfilesTrabajador"'::regclass AND a.grantee <> c.relowner
        """;

    private async Task<bool> ColumnaVigenteDesdeAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM pg_attribute
                            WHERE attrelid = 'public."PerfilesTrabajador"'::regclass AND attname = 'VigenteDesde' AND NOT attisdropped)
            """, conexion);
        return (bool)(await orden.ExecuteScalarAsync())!;
    }

    // Bajo el runtime del Tenant TEC, que la RLS deja ver; sin nombrar columnas, que el modelo de EF y la tabla pueden no compartir.
    private async Task<int> PerfilesAsync()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        return await tec.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "PerfilesTrabajador" """).SingleAsync();
    }

    private async Task<List<string>> FilasCompletasAsync()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        return await tec.Database.SqlQueryRaw<string>("""
            SELECT to_jsonb(p)::text AS "Value" FROM public."PerfilesTrabajador" p ORDER BY p."Id"
            """).ToListAsync();
    }

    // Definiciones y privilegios de las dos funciones, el disparador, las claves y los privilegios de la tabla.
    private async Task<List<string>> EstadoDelEsquemaAsync()
    {
        await using var propietario = Contexto(_tec.Id);
        var estado = await propietario.Database.SqlQueryRaw<string>("""
            SELECT pg_get_functiondef('public.app_inbound_perfiles_del_contrato(uuid)'::regprocedure) AS "Value"
            UNION ALL SELECT pg_get_functiondef('public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure)
            UNION ALL SELECT p.oid::regprocedure::text || ':' || p.proowner::regrole::text || ':'
                          || COALESCE(p.proacl, acldefault('f', p.proowner))::text
                        FROM pg_proc p
                       WHERE p.oid IN ('public.app_inbound_perfiles_del_contrato(uuid)'::regprocedure,
                                       'public.app_inbound_trabajadores_con_perfil_del_contrato(uuid, uuid, uuid, uuid)'::regprocedure)
            UNION ALL SELECT string_agg(tgname, ',' ORDER BY tgname) FROM pg_trigger
                       WHERE tgrelid = 'public."PerfilesTrabajador"'::regclass AND NOT tgisinternal
            UNION ALL SELECT string_agg(indexname || ':' || indexdef, ',' ORDER BY indexname) FROM pg_indexes
                       WHERE schemaname = 'public' AND tablename = 'PerfilesTrabajador'
            """).ToListAsync();
        estado.AddRange((await propietario.Database.SqlQueryRaw<string>(ConsultaPrivilegios).ToListAsync()).Order(StringComparer.Ordinal));
        return estado;
    }

    private DeclararPerfilTrabajadorCommand Solicitud() => new(_trabajador, "montador", ["soldadura"], ["polvo"], Convenio);

    // El repositorio lee clock_timestamp() después del cerrojo. Observar esa misma lectura evita
    // comparar la vigencia con otro reloj o con un now() anterior a la espera.
    private sealed class RepositorioConDiaObservado(CaeManagerDbContext contexto)
        : PerfilTrabajadorRepository(contexto), IPerfilTrabajadorRepository
    {
        public DateOnly Dia { get; private set; }

        async Task<DateOnly?> IPerfilTrabajadorRepository.BloquearYObtenerHoyAsync(Guid trabajadorId, CancellationToken cancellationToken)
        {
            var dia = await base.BloquearYObtenerHoyAsync(trabajadorId, cancellationToken);
            Dia = dia ?? throw new InvalidOperationException("No se encontró el Trabajador de la prueba.");
            return dia;
        }
    }

    private DeclararPerfilTrabajadorCommandHandler Handler(CaeManagerDbContext contexto, IPerfilTrabajadorRepository? repositorio = null)
    {
        var usuario = Usuario(_tec.Id, _usuarioTec);
        // La señal real (IN-43b). En este fixture no hay contratos de acceso y el handler registra y sigue si la señal falla,
        // así que aquí no se observa: la emisión la prueba LecturaInboundBajoRuntimeTests.Perfiles.
        return new(new AutorizacionInbound(usuario), usuario, new AlcanceDatosServiceFalso(),
            repositorio ?? new PerfilTrabajadorRepository(contexto), contexto, new TransaccionDeComando(contexto),
            new CaeManager.Infrastructure.Inbound.Senales.SenalizadorInboundEnBase(contexto),
            new TenantActualAmbiental { TenantId = _tec.Id }, new InvalidadorAlcanceInerte(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DeclararPerfilTrabajadorCommandHandler>.Instance);
    }

    private async Task AnonimizarTrabajadorAsync(CaeManagerDbContext contexto)
    {
        var trabajador = await contexto.Trabajadores.SingleAsync(t => t.Id == _trabajador);
        trabajador.Anonimizar(DiaDeNegocio.Hoy().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        await contexto.SaveChangesAsync();
    }

    private async Task<Guid> GuardarPerfilAsync()
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var alta = await Handler(tec).Handle(Solicitud(), CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        return alta.Valor;
    }

    private Task<int> InsertarAsync(CaeManagerDbContext contexto, Guid tenant, string convenio) =>
        contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "PerfilesTrabajador"
                ("Id", "TenantId", "TrabajadorId", "CodigoPuesto", "CodigoConvenio", "CodigosActividades", "CodigosRiesgos", "Version")
            VALUES ({Guid.NewGuid()}, {tenant}, {_trabajador}, 'montador', {convenio}, ARRAY[]::text[], ARRAY[]::text[], {Guid.NewGuid()})
            """);

    private async Task<PerfilTrabajador> GuardarVersionAsync(DateOnly dia, string puesto)
    {
        await using var tec = Contexto(_tec.Id, _usuarioTec);
        var version = PerfilTrabajador.Declarar(_trabajador, puesto, ["soldadura"], ["polvo"], Convenio, dia);
        tec.PerfilesTrabajador.Add(version);
        await tec.SaveChangesAsync();
        return version;
    }

    private static CurrentUserServiceFalso Usuario(Guid tenant, Guid usuario) =>
        new(usuario, Roles.Administrador, tenantOrigenId: tenant, papel: PapelActivo.TenantDeOrigen);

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

    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, IInterceptor? interceptor = null, bool reintentar = false)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuario is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (reintentar) n.EnableRetryOnFailure();
            });
        if (interceptor is not null)
            opciones.AddInterceptors(interceptor);
        if (usuario is { } id)
        {
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorFijo(ActorAuditoria.Normal(id))),
                new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(), Usuario(tenantId, id),
                    BaseDatosPostgresDePruebas.FirmanteContextoRls), new TenantSelladoInterceptor(tenant),
                new ConcurrenciaOptimistaInterceptor());
        }
        else
        {
            opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        }
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>Confirma de verdad y pierde la respuesta; <paramref name="antesDelReintento"/> corre con el cerrojo ya suelto.</summary>
    private sealed class PerderRespuestaDelCommit(string puesto, Func<Task>? antesDelReintento = null) : DbTransactionInterceptor
    {
        public (Guid Id, Guid Version)? VersionConfirmada { get; private set; }

        public override async Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (VersionConfirmada is not null)
                return;

            var guardada = eventData.Context!.ChangeTracker.Entries<PerfilTrabajador>()
                .Single(e => e.Entity.CodigoPuesto == puesto).Entity;
            VersionConfirmada = (guardada.Id, guardada.Version);
            if (antesDelReintento is not null)
                await antesDelReintento();
            throw new TimeoutException("Respuesta del COMMIT perdida después de confirmar.");
        }
    }

    private sealed class FallarAntesDelCommit : DbTransactionInterceptor
    {
        public int Intentos { get; private set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ++Intentos == 1
                ? throw new TimeoutException("La conexión falló antes de enviar el COMMIT.")
                : ValueTask.FromResult(result);
    }

    private sealed class LeerDiaAnteriorAlDelDisparador : DbCommandInterceptor
    {
        public int Lecturas { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            const string dia = "(pg_catalog.clock_timestamp() AT TIME ZONE 'Europe/Madrid')::date";
            if (command.CommandText.Contains(dia, StringComparison.Ordinal))
            {
                // Simula la lectura anterior a medianoche. PostgreSQL conserva su reloj real al ejecutar el disparador.
                command.CommandText = command.CommandText.Replace(dia, $"({dia} - 1)", StringComparison.Ordinal);
                Lecturas++;
            }
            return ValueTask.FromResult(result);
        }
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
