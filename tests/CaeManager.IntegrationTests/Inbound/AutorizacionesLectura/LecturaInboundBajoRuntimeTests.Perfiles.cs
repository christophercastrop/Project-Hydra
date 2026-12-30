using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.PerfilesTrabajador.Commands.DeclararPerfilTrabajador;
using CaeManager.Application.Inbound.Senales;
using CaeManager.Application.Tenants;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Senales;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Inbound.Senales;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// IN-43b, PR 1 (<c>AnadeLecturaPerfilesDelContratoInbound</c>) sobre el fixture de X-1: <c>app_inbound_perfiles_del_contrato</c>
/// da al Tenant TCE (X) el puesto, las Actividades y los riesgos del perfil de los Trabajadores de Y asignados y confirmados en
/// el contrato, con la misma condición que la lectura de Documentos (D-6), nunca el convenio (D-7), y cada lectura deja su
/// traza en Y (DN-c). La señal <c>PerfilTrabajadorCambiado</c> avisa solo a quien leería ese perfil.
/// </summary>
public partial class LecturaInboundBajoRuntimeTests
{
    private const string Puesto = "operario-mantenimiento";

    private sealed record FilaPerfil(Guid TrabajadorId, string CodigoPuesto, string[] CodigosActividades, string[] CodigosRiesgos);

    /// <summary>Perfiles de Ana (asignada y confirmada), Eva (asignación confirmada, eliminada) y Luis (sin asignación).</summary>
    private async Task<Guid> DeclararPerfilesAsync()
    {
        await using var contexto = Contexto(_contratista.Id);
        // Luis es el único Trabajador de Y que no es Ana, Eva ni Iker (el nombre puede ir cifrado: no se filtra por él).
        var luis = await contexto.Trabajadores.Where(t => t.Id != _ana && t.Id != _eva && t.Id != _iker).Select(t => t.Id).SingleAsync();
        var hoy = await DiaDeLecturaAsync(contexto);
        foreach (var trabajador in new[] { _ana, _eva, luis })
            contexto.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(
                trabajador, Puesto, ["trabajos-en-altura"], ["caida-a-distinto-nivel", "riesgo-electrico"], "12345678901234",
                hoy));
        await contexto.SaveChangesAsync();
        return luis;
    }

    [Fact]
    public async Task La_lectura_de_perfiles_devuelve_la_version_vigente_hoy_y_no_la_de_ayer_ni_la_de_manana()
    {
        // P-6: con versiones de ayer, hoy y mañana, el Tenant TCE lee la de hoy, una sola fila por Trabajador.
        await using var lectura = Contexto(_lector.Id, _usuarioLector, propietarioFirmado: true);
        await using var transaccion = await lectura.Database.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lectura);
        await using (var contexto = Contexto(_contratista.Id))
        {
            // Reconstruye un historial que ya existía al empezar el día. El disparador queda activo al confirmar la siembra.
            await using var siembra = await contexto.Database.BeginTransactionAsync();
            await contexto.Database.ExecuteSqlRawAsync(
                """ALTER TABLE public."PerfilesTrabajador" DISABLE TRIGGER "TR_PerfilesTrabajador_VersionEmpezadaNoCambia" """);
            var ayer = PerfilTrabajador.Declarar(_ana, "puesto-de-ayer", [], [], "12345678901234", hoy.AddDays(-1));
            var deHoy = ayer.Cambiar(Puesto, ["trabajos-en-altura"], ["riesgo-electrico"], "12345678901234", hoy.AddDays(-1))!;
            var manana = deHoy.Cambiar("puesto-de-manana", [], [], "12345678901234", hoy)!;
            contexto.PerfilesTrabajador.AddRange(ayer, deHoy, manana);
            await contexto.SaveChangesAsync();
            await contexto.Database.ExecuteSqlRawAsync(
                """ALTER TABLE public."PerfilesTrabajador" ENABLE TRIGGER "TR_PerfilesTrabajador_VersionEmpezadaNoCambia" """);
            await siembra.CommitAsync();
        }

        var filas = await PerfilesAsync(lectura, _vigente.Id);
        await transaccion.CommitAsync();

        filas.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new FilaPerfil(_ana, Puesto, ["trabajos-en-altura"], ["riesgo-electrico"]));
        (await TrazasDePerfilesAsync()).Should().ContainSingle();

        await using var lectorRuntime = Contexto(_lector.Id, _usuarioLector);
        (await lectorRuntime.PerfilesTrabajador.IgnoreQueryFilters().CountAsync())
            .Should().Be(0, "la RLS oculta al Tenant TCE todas las versiones, también la de mañana");
    }

    // El SQL directo permite comprobar también las columnas exactas (D-7) y las condiciones de la propia función.
    private async Task<List<FilaPerfil>> PerfilesAsync(Guid tenant, Guid usuario, Guid contrato)
    {
        await using var contexto = Contexto(tenant, usuario, propietarioFirmado: true);
        await contexto.Database.OpenConnectionAsync();
        return await PerfilesAsync(contexto, contrato);
    }

    private static async Task<List<FilaPerfil>> PerfilesAsync(CaeManagerDbContext contexto, Guid contrato)
    {
        await using var comando = contexto.Database.GetDbConnection().CreateCommand();
        comando.Transaction = contexto.Database.CurrentTransaction?.GetDbTransaction();
        comando.CommandText = "SELECT * FROM public.app_inbound_perfiles_del_contrato(@contrato)";
        comando.Parameters.Add(new NpgsqlParameter("contrato", contrato));
        await using var lector = await comando.ExecuteReaderAsync();
        var columnas = Enumerable.Range(0, lector.FieldCount).Select(lector.GetName).ToList();
        columnas.Should().Equal(["TrabajadorId", "CodigoPuesto", "CodigosActividades", "CodigosRiesgos"],
            "D-7: el convenio, la versión y cualquier otro campo del perfil no salen del Tenant TEC");
        var filas = new List<FilaPerfil>();
        while (await lector.ReadAsync())
            filas.Add(new FilaPerfil(lector.GetGuid(0), lector.GetString(1), lector.GetFieldValue<string[]>(2), lector.GetFieldValue<string[]>(3)));
        return filas;
    }

    private async Task<List<AccesoLecturaInbound>> TrazasDePerfilesAsync() =>
        (await AccesosEnElTenantPropietarioAsync()).Where(a => a.Tipo == TipoAccesoLecturaInbound.Perfiles).ToList();

    [Fact]
    public async Task Con_la_condicion_de_X1_el_Tenant_TCE_lee_solo_el_perfil_de_los_asignados_confirmados_y_deja_traza()
    {
        await DeclararPerfilesAsync();

        var filas = await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id);

        filas.Should().ContainSingle("Eva está eliminada, Iker anonimizado y sin perfil, y Luis no está asignado")
            .Which.Should().BeEquivalentTo(new FilaPerfil(_ana, Puesto, ["trabajos-en-altura"], ["caida-a-distinto-nivel", "riesgo-electrico"]));

        var traza = (await TrazasDePerfilesAsync()).Should().ContainSingle("una fila por lectura, como el Listado").Subject;
        (traza.TenantId, traza.ConsentimientoId, traza.AutorizacionId, traza.ContratoAccesoId, traza.TenantLectorId, traza.UsuarioId, traza.DocumentoId)
            .Should().Be((_contratista.Id, (Guid?)_consentimiento, (Guid?)null, _vigente.Id, _lector.Id, _usuarioLector, (Guid?)null));

        await using var lectorRuntime = Contexto(_lector.Id, _usuarioLector);
        (await lectorRuntime.PerfilesTrabajador.IgnoreQueryFilters().CountAsync())
            .Should().Be(0, "fuera de la función, la RLS sigue ocultando al Tenant TCE la tabla del Tenant TEC");
    }

    [Fact]
    public async Task Sin_consentimiento_no_hay_perfil_ni_traza()
    {
        await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("D-6: sin consentimiento quedan las capas del contrato");
        (await TrazasDePerfilesAsync()).Should().BeEmpty("una lectura que no se dio no deja traza");
    }

    [Fact]
    public async Task Una_asignacion_sin_confirmar_o_un_Trabajador_anonimizado_no_dan_su_perfil()
    {
        var luis = await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, _vigente.CentroId, luis, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId)
            .Should().Equal([_ana], "la asignación de Luis está pendiente de confirmar por el Tenant TCE");

        await using (var propietario = Contexto(_contratista.Id))
        {
            var ana = await propietario.Trabajadores.SingleAsync(t => t.Id == _ana);
            ana.Anonimizar(DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("C4: un Trabajador anonimizado no se lee");
    }

    [Fact]
    public async Task Una_asignacion_retirada_o_confirmada_en_otro_Centro_no_da_el_perfil()
    {
        var luis = await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var deAna = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == _ana && a.ContratoAccesoId == _vigente.Id);
            deAna.Retirar(_usuarioContratista, DateTime.UtcNow);
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, _vigente.Id, Guid.NewGuid(), luis, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }

        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id)).Should().Be(1, "control: la de Luis queda Confirmada");

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty(
            "la asignación de Ana está retirada y la de Luis es para un Centro que no es el actual del contrato");
        (await TrazasDePerfilesAsync()).Should().ContainSingle("C1 a C3 se cumplen: la lectura se dio, sin Trabajadores");
    }

    [Fact]
    public async Task Otro_Tenant_TCE_no_lee_el_perfil_ni_por_el_contrato_ajeno_ni_por_el_suyo_sin_confirmacion()
    {
        await DeclararPerfilesAsync();

        (await PerfilesAsync(_otroLector.Id, _usuarioOtroLector, _vigente.Id)).Should().BeEmpty("el contrato es de X, no de Z");
        (await PerfilesAsync(_otroLector.Id, _usuarioOtroLector, _deOtroLector.Id)).Should().BeEmpty("Y no ha confirmado a Z ni le ha asignado nadie");
        (await PerfilesAsync(_lector.Id, _usuarioLector, _otroDestinatario.Id)).Should().BeEmpty("la asignación de Ana en ese contrato es para W");
        (await TrazasDePerfilesAsync()).Should().HaveCount(1, "solo la lectura de X por _otroDestinatario cumplió C1 a C3, aunque sin Trabajadores");
    }

    [Fact]
    public async Task La_senal_de_perfil_avisa_solo_a_quien_leeria_ese_perfil()
    {
        var luis = await DeclararPerfilesAsync();

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            foreach (var objeto in new[] { _ana, _ana, luis, _eva, _deTrabajador })
                await tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"PerfilTrabajadorCambiado"}, {objeto})");
            await tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"DocumentoSubido"}, {_ana})");
        }

        await using var tce = Contexto(_lector.Id);
        var senales = await tce.SenalesInbound.Select(s => new { s.Tipo, s.ObjetoId, s.ContratoAccesoId, s.TenantOrigenId }).ToListAsync();
        senales.Should().ContainSingle("idempotente, y ni Luis (sin asignación), ni Eva (eliminada), ni un Documento, ni un Trabajador como Documento")
            .Which.Should().Be(new { Tipo = TipoSenalInbound.PerfilTrabajadorCambiado, ObjetoId = _ana, ContratoAccesoId = _vigente.Id, TenantOrigenId = _contratista.Id });

        await using var otro = Contexto(_otroLector.Id);
        (await otro.SenalesInbound.CountAsync()).Should().Be(0, "Z no leería el perfil de Ana");
    }

    [Fact]
    public async Task Con_una_sola_version_que_empieza_manana_ni_se_lee_ni_se_senala()
    {
        // Revisión Codex de la #383, baja 5: la señal usa el mismo corte por día que la lectura. Mata: quitar el corte de
        // app_inbound_trabajadores_con_perfil_del_contrato (avisaría de un perfil que la lectura no da).
        // La señal y la lectura tienen identidades distintas. La versión empieza después de ambos cortes.
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var senal = await tec.Database.BeginTransactionAsync();
        var diaSenal = await DiaDeLecturaAsync(tec);
        await using var lectura = Contexto(_lector.Id, _usuarioLector, propietarioFirmado: true);
        await using var transaccion = await lectura.Database.BeginTransactionAsync();
        var hoy = await DiaDeLecturaAsync(lectura);
        var manana = (hoy > diaSenal ? hoy : diaSenal).AddDays(1);
        await using (var contexto = Contexto(_contratista.Id))
        {
            contexto.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(
                _ana, Puesto, ["trabajos-en-altura"], ["riesgo-electrico"], "12345678901234",
                manana));
            await contexto.SaveChangesAsync();
        }

        (await PerfilesAsync(lectura, _vigente.Id)).Should().BeEmpty("la única versión aún no ha empezado");
        await transaccion.CommitAsync();
        await SenalarPerfilAsync(tec, _ana);
        await senal.CommitAsync();
        (await SenalesDePerfilDelLectorAsync()).Should().BeEmpty("no se avisa de un perfil que la lectura no daría");

        // El disparador rechaza una versión desde hoy si ya hay una sucesora futura: el control parte sin ella.
        await using (var propietario = new NpgsqlConnection(_cadena))
        {
            await propietario.OpenAsync();
            await using var borrar = new NpgsqlCommand("""DELETE FROM public."PerfilesTrabajador" WHERE "TrabajadorId" = @t""", propietario);
            borrar.Parameters.AddWithValue("t", _ana);
            (await borrar.ExecuteNonQueryAsync()).Should().Be(1, "solo existía la versión futura");
        }

        await using var control = await tec.Database.BeginTransactionAsync();
        var diaControl = await DiaDeLecturaAsync(tec);
        await using (var contexto = Contexto(_contratista.Id))
        {
            contexto.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(
                _ana, Puesto, ["trabajos-en-altura"], ["riesgo-electrico"], "12345678901234", diaControl));
            await contexto.SaveChangesAsync();
        }

        await SenalarPerfilAsync(tec, _ana);
        await control.CommitAsync();
        (await SenalesDePerfilDelLectorAsync()).Should().Equal([_ana], "control: con una versión vigente hoy, sí");
    }

    private async Task SenalarPerfilAsync(Guid trabajador)
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await SenalarPerfilAsync(tec, trabajador);
    }

    private static Task SenalarPerfilAsync(CaeManagerDbContext tec, Guid trabajador) =>
        tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"PerfilTrabajadorCambiado"}, {trabajador})");

    private async Task<List<Guid>> SenalesDePerfilDelLectorAsync()
    {
        await using var tce = Contexto(_lector.Id);
        return await tce.SenalesInbound.Where(s => s.Tipo == TipoSenalInbound.PerfilTrabajadorCambiado).Select(s => s.ObjetoId).ToListAsync();
    }

    [Fact]
    public async Task El_senalizador_de_la_aplicacion_emite_la_senal_de_perfil_bajo_runtime()
    {
        // PR 2a: el SenalizadorInboundEnBase que usa DeclararPerfilTrabajadorCommandHandler (fuera de transacción, como él), no
        // el literal en SQL. Mata: enrutar el método de perfil al tipo DocumentoSubido (no avisaría a nadie, sin error) o una
        // errata en el tipo (22023, que aquí sí se ve porque no hay handler que lo trague).
        await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            await new SenalizadorInboundEnBase(tec).SenalarPerfilTrabajadorCambiadoAsync(_ana);
        }

        await using var tce = Contexto(_lector.Id);
        (await tce.SenalesInbound.Select(s => new { s.Tipo, s.ObjetoId, s.ContratoAccesoId, s.TenantOrigenId }).ToListAsync()).Should().ContainSingle()
            .Which.Should().Be(new { Tipo = TipoSenalInbound.PerfilTrabajadorCambiado, ObjetoId = _ana, ContratoAccesoId = _vigente.Id, TenantOrigenId = _contratista.Id });
    }

    [Fact]
    public async Task Declarar_el_perfil_bajo_runtime_emite_la_senal_para_el_Tenant_TCE_con_lectura()
    {
        var usuarioTec = new CurrentUserServiceFalso(_usuarioContratista, Roles.Administrador,
            tenantOrigenId: _contratista.Id, papel: PapelActivo.TenantDeOrigen);
        await using var tec = Contexto(_contratista.Id, usuarioActual: usuarioTec);
        (await tec.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");

        var servicios = new ServiceCollection();
        servicios.AddLogging();
        servicios.AddApplication();
        servicios.AddSingleton<ICurrentUserService>(usuarioTec);
        servicios.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = _contratista.Id });
        servicios.AddSingleton(tec);
        servicios.AddScoped<CaeManager.Application.Operaciones.ICoberturaGestionInbound,
            CaeManager.Infrastructure.Operaciones.ResponsabilidadInbound>();
        servicios.AddSingleton<IUnitOfWork>(tec);
        // P-6 (#383): el comando declara dentro de su transacción, con el cerrojo por Tenant propietario y Trabajador.
        servicios.AddSingleton<ITransaccionDeComando>(new TransaccionDeComando(tec));
        servicios.AddSingleton<ITenantsQueryContext>(tec);
        servicios.AddScoped<IAlcanceDatosService, AlcanceDatosServiceFalso>();
        servicios.AddScoped<IPerfilTrabajadorRepository, PerfilTrabajadorRepository>();
        servicios.AddScoped<ISenalizadorInbound, SenalizadorInboundEnBase>();

        await using var proveedor = servicios.BuildServiceProvider();
        await using var ambito = proveedor.CreateAsyncScope();
        var resultado = await ambito.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new DeclararPerfilTrabajadorCommand(_ana, Puesto, [], [], "12345678901234"));
        resultado.EsExitoso.Should().BeTrue();

        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var senales = await tce.SenalesInbound.Select(s => new { s.Tipo, s.ObjetoId, s.ContratoAccesoId, s.TenantOrigenId }).ToListAsync();
        senales.Should().ContainSingle().Which.Should().Be(new
        {
            Tipo = TipoSenalInbound.PerfilTrabajadorCambiado,
            ObjetoId = _ana,
            ContratoAccesoId = _vigente.Id,
            TenantOrigenId = _contratista.Id,
        });
    }

    [Fact]
    public async Task Con_la_asignacion_confirmada_y_sin_perfil_declarado_no_hay_senal_y_al_declararlo_si()
    {
        // Lectura y señal comparten el predicado: sin perfil, la lectura no devuelve a Ana y la señal no avisa de ella.
        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("Ana no tiene perfil declarado");
        await SenalarPerfilAsync(_ana);
        (await SenalesDePerfilDelLectorAsync()).Should().BeEmpty("no se avisa de un perfil que la lectura no daría");

        await DeclararPerfilesAsync();
        await SenalarPerfilAsync(_ana);
        (await SenalesDePerfilDelLectorAsync()).Should().Equal([_ana], "control: con el perfil declarado la misma señal sí avisa");
        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId).Should().Equal([_ana]);
    }

    [Fact]
    public async Task Revocado_el_par_con_el_consentimiento_global_vigente_no_hay_perfil_traza_ni_senal_y_restablecido_si()
    {
        await DeclararPerfilesAsync();
        RevocacionLecturaTenantTce revocacion;
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            revocacion = RevocacionLecturaTenantTce.Revocar(_lector.Id, _usuarioContratista, DateTime.UtcNow);
            tec.RevocacionesLecturaTenantTce.Add(revocacion);
            await tec.SaveChangesAsync();
            (await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).RevocadoEnUtc
                .Should().BeNull("control: solo se revoca el par; el consentimiento global sigue vigente");
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Should().BeEmpty("revocación del par vigente para el Tenant TCE");
        (await TrazasDePerfilesAsync()).Should().BeEmpty("una lectura que no se dio no deja traza");
        await SenalarPerfilAsync(_ana);
        (await SenalesDePerfilDelLectorAsync()).Should().BeEmpty("el Tenant TCE revocado no leería el perfil de Ana");

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.RevocacionesLecturaTenantTce.SingleAsync(r => r.Id == revocacion.Id)).Restablecer(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId).Should().Equal([_ana], "control: restablecido, lee");
        (await TrazasDePerfilesAsync()).Should().ContainSingle();
        await SenalarPerfilAsync(_ana);
        (await SenalesDePerfilDelLectorAsync()).Should().Equal([_ana], "control: restablecido, la señal avisa");
    }

    // Solo en el fixture. La función deja traza y el llamante no debe poder revertirla (DN-c).
    internal static async Task<IReadOnlyList<PerfilInboundDto>> PerfilesFueraDeTransaccionAsync(CaeManagerDbContext contexto, Guid contrato)
    {
        if (contexto.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La lectura de perfiles no puede ir dentro de una transacción.");
        await contexto.Database.OpenConnectionAsync();
        try
        {
            var filas = await PerfilesAsync(contexto, contrato);
            return filas.Select(p => new PerfilInboundDto(p.TrabajadorId, p.CodigoPuesto, p.CodigosActividades, p.CodigosRiesgos)).ToList();
        }
        finally
        {
            await contexto.Database.CloseConnectionAsync();
        }
    }

    // Con la identidad propietaria y el contexto firmado se comprueba la lectura positiva sin conceder EXECUTE.
    private CaeManagerDbContext ContextoQueEjecuta(Guid tenant, Guid usuario) => Contexto(tenant, usuario, propietarioFirmado: true);

    [Fact]
    public async Task Con_el_contexto_firmado_la_funcion_devuelve_los_perfiles_legibles_y_deja_traza()
    {
        await DeclararPerfilesAsync();
        IReadOnlyList<PerfilInboundDto> perfiles;
        await using (var contexto = ContextoQueEjecuta(_lector.Id, _usuarioLector))
            perfiles = await PerfilesFueraDeTransaccionAsync(contexto, _vigente.Id);

        perfiles.Should().ContainSingle("Eva está eliminada, Iker anonimizado y sin perfil, y Luis no está asignado")
            .Which.Should().BeEquivalentTo(new PerfilInboundDto(_ana, Puesto, ["trabajos-en-altura"], ["caida-a-distinto-nivel", "riesgo-electrico"]));
        var traza = (await TrazasDePerfilesAsync()).Should().ContainSingle("la lectura SQL deja su traza, confirmada").Subject;
        (traza.TenantId, traza.ContratoAccesoId, traza.TenantLectorId, traza.UsuarioId)
            .Should().Be((_contratista.Id, _vigente.Id, _lector.Id, _usuarioLector));

        await using (var otro = ContextoQueEjecuta(_otroLector.Id, _usuarioOtroLector))
            (await PerfilesFueraDeTransaccionAsync(otro, _vigente.Id))
                .Should().BeEmpty("control: el contrato es de X; el lector no deja que Z lo elija");
        (await TrazasDePerfilesAsync()).Should().ContainSingle("una lectura que no se dio no deja traza");
    }

    [Fact]
    public async Task La_lectura_de_perfiles_del_fixture_rechaza_la_transaccion_de_EF_y_la_ambiental_antes_de_llamar()
    {
        // DN-c: el rollback del llamante borraría la traza de una lectura ya entregada. La guarda va antes de la llamada: si el
        // lector llamara, con esta identidad devolvería el perfil de Ana en vez de lanzar.
        await DeclararPerfilesAsync();
        await using (var contexto = ContextoQueEjecuta(_lector.Id, _usuarioLector))
        {
            await using (var transaccion = await contexto.Database.BeginTransactionAsync())
            {
                var enEf = () => PerfilesFueraDeTransaccionAsync(contexto, _vigente.Id);
                await enEf.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no puede ir dentro de una transacción*");
                await transaccion.CommitAsync();
            }

            using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            {
                var ambiental = () => PerfilesFueraDeTransaccionAsync(contexto, _vigente.Id);
                await ambiental.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no puede ir dentro de una transacción*");
            }
        }

        (await TrazasDePerfilesAsync()).Should().BeEmpty("la transacción de EF se confirmó, y aun así no hay traza: no se llamó");

        await using (var fuera = ContextoQueEjecuta(_lector.Id, _usuarioLector))
            (await PerfilesFueraDeTransaccionAsync(fuera, _vigente.Id)).Select(p => p.TrabajadorId)
                .Should().Equal([_ana], "control: fuera de la transacción, la misma consulta lee");
        (await TrazasDePerfilesAsync()).Should().ContainSingle("control: y deja traza");
    }

    [Fact]
    public async Task Bajo_cae_app_runtime_se_deniega_la_funcion_de_perfiles()
    {
        // Sin consumidor, sin EXECUTE (decisión del 2026-12-08).
        await DeclararPerfilesAsync();
        await using (var contexto = Contexto(_lector.Id, _usuarioLector))
        {
            (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
            (await contexto.Database.SqlQueryRaw<bool>("SELECT public.app_ctx_valido() AS \"Value\"").SingleAsync())
                .Should().BeTrue("control: el runtime lleva el contexto firmado del Tenant lector; lo que falta es el permiso");
            var llamada = () => PerfilesFueraDeTransaccionAsync(contexto, _vigente.Id);
            var error = (await llamada.Should().ThrowAsync<PostgresException>()).Which;
            error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            error.MessageText.Should().Contain("app_inbound_perfiles_del_contrato", "lo niega el permiso sobre la función")
                .And.NotContain("Sin contexto firmado", "no la guardia del contexto, que está firmado");
        }

        // Observable: con permiso, la llamada (autocommit, con contexto válido y C1 a C4 cumplidas) habría dejado su traza.
        (await TrazasDePerfilesAsync()).Should().BeEmpty("la llamada no llegó a ejecutarse");
        await using (var conPermiso = ContextoQueEjecuta(_lector.Id, _usuarioLector))
            (await PerfilesFueraDeTransaccionAsync(conPermiso, _vigente.Id)).Select(p => p.TrabajadorId)
                .Should().Equal([_ana], "control: el mismo contexto firmado, con una identidad que la ejecuta, lee");
        (await TrazasDePerfilesAsync()).Should().ContainSingle("control: esa lectura sí deja traza");
    }

    [Fact]
    public async Task Sin_contexto_firmado_la_lectura_de_perfiles_responde_42501()
    {
        await DeclararPerfilesAsync();
        // Identidad propietaria, que sí ejecuta la función, sin contexto firmado: el 42501 es el de la guardia del contexto,
        // no el de un permiso sobre la función.
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_perfiles_del_contrato(@contrato)", conexion);
            comando.Parameters.AddWithValue("contrato", _vigente.Id);
            var error = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());
            error.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin autorización»");
            error.MessageText.Should().Contain("Sin contexto firmado");
        }

        // Sin aserción de «sin traza»: el RAISE aborta la sentencia y deshace cualquier escritura suya, así que esa ausencia
        // no distinguiría si la guardia corre antes o después del INSERT. El orden lo fija LecturaPerfilesDelContratoEsquemaTests.
        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId)
            .Should().Equal([_ana], "control: con el contexto firmado la misma llamada lee");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_la_lectura_de_perfiles_responde_25000(System.Data.IsolationLevel aislamiento)
    {
        await DeclararPerfilesAsync();
        await using (var contexto = Contexto(_lector.Id, _usuarioLector, propietarioFirmado: true))
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(aislamiento);
            var llamada = () => contexto.Database
                .SqlQueryRaw<Guid>("SELECT \"TrabajadorId\" AS \"Value\" FROM public.app_inbound_perfiles_del_contrato({0})", _vigente.Id).ToListAsync();
            (await llamada.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000",
                "con la instantánea de la transacción no vería una revocación del par ya confirmada");
        }

        // Sin aserción de «sin traza» (revisión de la ronda 2): una traza escrita antes del RAISE la desharían igual el aborto
        // de la sentencia y el rollback de la transacción, así que su ausencia no observaría la guardia. Que la guardia va antes
        // de leer y de trazar lo fija LecturaPerfilesDelContratoEsquemaTests; aquí, el SQLSTATE y el control positivo.
        (await PerfilesAsync(_lector.Id, _usuarioLector, _vigente.Id)).Select(f => f.TrabajadorId)
            .Should().Equal([_ana], "control: en READ COMMITTED la misma llamada lee");
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task Fuera_de_READ_COMMITTED_la_senal_de_perfil_responde_25000_y_la_de_Documento_no_cambia(System.Data.IsolationLevel aislamiento)
    {
        await DeclararPerfilesAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            await using (var transaccion = await tec.Database.BeginTransactionAsync(aislamiento))
            {
                var perfil = () => tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"PerfilTrabajadorCambiado"}, {_ana})");
                (await perfil.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("25000",
                    "con la instantánea de la transacción avisaría a un Tenant TCE cuyo par se revocó antes de la sentencia");
            }

            // DocumentoSubido conserva el comportamiento anterior también en este aislamiento.
            await using (var transaccion = await tec.Database.BeginTransactionAsync(aislamiento))
            {
                await tec.Database.ExecuteSqlAsync($"SELECT app_inbound_senalar({"DocumentoSubido"}, {_deTrabajador})");
                await transaccion.CommitAsync();
            }
        }

        await using (var tce = Contexto(_lector.Id))
        {
            (await tce.SenalesInbound.Select(s => new { s.Tipo, s.ObjetoId }).ToListAsync()).Should().ContainSingle()
                .Which.Should().Be(new { Tipo = TipoSenalInbound.DocumentoSubido, ObjetoId = _deTrabajador },
                    "la de Documento se emite en este aislamiento como antes, y la de perfil no");
        }

        await SenalarPerfilAsync(_ana);
        (await SenalesDePerfilDelLectorAsync()).Should().Equal([_ana], "control: en READ COMMITTED la misma señal de perfil avisa");
    }
}
