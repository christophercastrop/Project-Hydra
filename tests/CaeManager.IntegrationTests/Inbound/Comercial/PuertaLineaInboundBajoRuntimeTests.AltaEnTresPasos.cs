using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.FijarCondicionesContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Comercial;

/// <summary>
/// El alta en tres pasos y el contrato general del Centro sobre la composición real y bajo <c>cae_app_runtime</c>: lo que
/// deciden las restricciones de la base, lo que se propaga a todas las Empresas contratistas del contrato general y los
/// requisitos que se guardan con el contrato o no se guardan.
/// </summary>
public partial class PuertaLineaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Alta_concurrente_reintento_conflicto_y_segunda_operacion_legitima()
    {
        var e = await SembrarEscenarioAsync();
        var alta = Alta(e, e.Moncayo) with { Nombre = "Mantenimiento anual" };
        var respuestas = await Task.WhenAll(DarDeAltaAsync(alta), DarDeAltaAsync(alta with { }));
        respuestas.Should().OnlyContain(r => r.EsExitoso);
        var id = respuestas[0].Valor;
        respuestas[1].Valor.Should().Be(id);
        (await DarDeAltaAsync(alta)).Valor.Should().Be(id);
        (await DarDeAltaAsync(alta with { ContactoNombre = "Otra persona" })).Error.Codigo
            .Should().Be("ContratoAcceso.OperacionEnConflicto");
        var otra = await DarDeAltaAsync(alta with { OperacionAltaId = Guid.NewGuid() });
        otra.Valor.Should().NotBe(id);

        await using var db = ContextoDeSiembra(_tce.Id);
        var contratos = db.ContratosAcceso.Where(c => c.TenantId == _tce.Id && c.CentroId == e.Centro);
        (await contratos.CountAsync(c => c.OperacionAltaId == alta.OperacionAltaId)).Should().Be(1);
        (await contratos.CountAsync()).Should().Be(2);
    }

    private sealed record Escenario(Guid Cliente, Guid Centro, Guid Moncayo, Guid Ebro);

    [Fact]
    public async Task El_alta_mixta_separa_las_notas_por_contrato_y_por_Tenant_propietario()
    {
        var e = await SembrarEscenarioAsync();
        var general = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { ComoContratoGeneral = true, Notas = "Moncayo" })).Valor;
        var sur = new Centro(e.Cliente, e.Cliente, "Nave sur");
        await using (var db = ContextoDeSiembra(_tce.Id))
        {
            db.Centros.Add(sur);
            await db.SaveChangesAsync();
        }

        var grupo = new CrearContratosAccesoCommand(Alta(e, e.Ebro) with { Notas = "Solo Sur" }, [sur.Id])
        {
            PorCentro = new Dictionary<Guid, EleccionDelCentro>
            {
                [e.Centro] = new(general) { Notas = "Solo Norte" },
                [sur.Id] = new()
            }
        };
        var resultado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], grupo);
        resultado.EsExitoso.Should().BeTrue(Codigo(resultado));
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], grupo)).Valor.Should().Be(2);
        var cambios = grupo.PorCentro.ToDictionary(p => p.Key, p => p.Value);
        cambios[e.Centro] = cambios[e.Centro] with { Notas = "Otra nota" };
        var repetida = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], grupo with { PorCentro = cambios });
        repetida.Error.Codigo.Should().Be("ContratoAcceso.OperacionEnConflicto");
        var filas = await FilasAsync();
        filas.Should().HaveCount(3);
        filas.Single(c => c.Id == general).Notas.Should().Be("Moncayo");
        filas.Single(c => c.CentroId == e.Centro && c.Id != general).Notas.Should().Be("Solo Norte");
        filas.Single(c => c.CentroId == sur.Id).Notas.Should().Be("Solo Sur");
        await using var otro = ContextoDeSiembra(_otro.Id);
        (await otro.ContratosAcceso.AnyAsync(c => c.CentroId == e.Centro || c.CentroId == sur.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Un_Centro_tiene_un_solo_contrato_general_y_cada_Empresa_contratista_entra_una_vez()
    {
        var e = await SembrarEscenarioAsync();
        var general = await DarDeAltaAsync(Alta(e, e.Moncayo) with { Nombre = "Mantenimiento 2027", ComoContratoGeneral = true });
        general.EsExitoso.Should().BeTrue(Codigo(general));

        var otroGeneral = await DarDeAltaAsync(Alta(e, e.Ebro) with { ComoContratoGeneral = true });
        otroGeneral.Error.Codigo.Should().Be(ContratoAccesoErrores.GeneralYaExiste.Codigo);

        var asignada = await DarDeAltaAsync(Alta(e, e.Ebro) with { AsignarAContratoGeneralId = general.Valor });
        asignada.EsExitoso.Should().BeTrue(Codigo(asignada));
        (await DarDeAltaAsync(Alta(e, e.Ebro) with { AsignarAContratoGeneralId = general.Valor }))
            .Error.Codigo.Should().Be(ContratoAccesoErrores.EmpresaYaEnGeneral.Codigo);

        await using var db = ContextoDeSiembra(_tce.Id);
        var filas = await db.ContratosAcceso.ToListAsync();
        filas.Should().HaveCount(2).And.OnlyContain(c => c.ContratoGeneralId == general.Valor && c.Nombre == "Mantenimiento 2027");

        // Sin la comprobación previa del comando, el índice rechaza a la misma Empresa contratista y se responde igual.
        var repetida = ContratoAcceso.CrearEnGeneral(filas.Single(c => c.Id == general.Valor), e.Ebro, null);
        db.ContratosAcceso.Add(repetida);
        (await ContratoGeneral.GuardarAsync(repetida, db, CancellationToken.None))!.Codigo
            .Should().Be(ContratoAccesoErrores.EmpresaYaEnGeneral.Codigo);
    }

    [Fact]
    public async Task El_guardado_abierto_antes_de_la_primera_cartera_solo_vuelve_a_admitirse_tras_la_ultima()
    {
        var e = await SembrarEscenarioAsync();
        var id = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { Notas = "Anterior" })).Valor;
        var guardado = new ActualizarContratoAccesoCommand(id, null, CambioNotasContrato.Fijar("Posterior"), await VersionAsync(id));
        await using var db = ContextoDeSiembra(_tce.Id);
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Externa(_tce.Id, _otro.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal,
            ahora.AddDays(-1), null, ahora);
        db.AsignacionesOperacion.Add(operacion);
        await db.SaveChangesAsync();
        var carteras = Enumerable.Range(0, 2).Select(_ => AsignacionCartera.Externa(operacion, Guid.NewGuid(), "GestorCae",
            AmbitoAsignacion.Universal, ahora.AddHours(-1), null, ahora)).ToArray();
        db.AsignacionesCartera.AddRange(carteras);
        await db.SaveChangesAsync();
        var gestion = new LineaInboundVigenteQuery { ExigirGestion = true };
        foreach (var cartera in carteras)
        {
            (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new LineaInboundVigenteQuery())).Should().BeTrue();
            (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], gestion)).Should().BeFalse();
            var denegado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], guardado);
            denegado.Error.Codigo.Should().Be(AutorizacionInboundErrores.SinCapacidad.Codigo);
            (await FilasAsync()).Single().Notas.Should().Be("Anterior");
            cartera.Cerrar(MotivoCierreAsignacion.RetiradaPorElOperador, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], gestion)).Should().BeTrue();
        var admitido = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], guardado);
        admitido.EsExitoso.Should().BeTrue(Codigo(admitido));
        (await FilasAsync()).Single().Notas.Should().Be("Posterior");
    }

    [Fact]
    public async Task La_primera_Participacion_corta_no_deja_hueco_para_otro_general()
    {
        var e = await SembrarEscenarioAsync();
        var hoy = DiaDeNegocio.Hoy();
        var primero = await DarDeAltaAsync(Alta(e, e.Moncayo) with
        {
            ComoContratoGeneral = true,
            Periodo = new(hoy.AddDays(10), hoy.AddDays(12))
        });
        primero.EsExitoso.Should().BeTrue(Codigo(primero));
        var solapado = await DarDeAltaAsync(Alta(e, e.Ebro) with
        {
            ComoContratoGeneral = true,
            FechaInicio = hoy.AddDays(15)
        });
        solapado.Error.Codigo.Should().Be(ContratoAccesoErrores.GeneralYaExiste.Codigo);
    }

    [Fact]
    public async Task El_periodo_de_la_Participacion_se_valida_con_el_general_del_Tenant_y_se_conserva_al_renovar()
    {
        var e = await SembrarEscenarioAsync();
        var hoy = DiaDeNegocio.Hoy();
        var general = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { FechaFin = hoy.AddDays(30), ComoContratoGeneral = true })).Valor;
        var alta = Alta(e, e.Ebro) with { AsignarAContratoGeneralId = general, Periodo = new(hoy.AddDays(1), hoy.AddDays(15)) };
        var fuera = await DarDeAltaAsync(alta with { Periodo = new(hoy, hoy.AddDays(31)) });
        fuera.Error.Codigo.Should().Be("ContratoAcceso.PeriodoInvalido");
        var asignada = (await DarDeAltaAsync(alta)).Valor;
        (await DarDeAltaAsync(alta)).Valor.Should().Be(asignada);
        (await DarDeAltaAsync(alta with { Periodo = new(hoy.AddDays(1), hoy.AddDays(16)) }))
            .Error.Codigo.Should().Be("ContratoAcceso.OperacionEnConflicto");
        var recorte = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new ActualizarContratoAccesoCommand(
            general, hoy.AddDays(14), CambioNotasContrato.Fijar("No guardar"), await VersionAsync(general)));
        recorte.EsFallido.Should().BeTrue();
        (await FilasAsync()).Single(c => c.Id == general).FechaFin.Should().Be(hoy.AddDays(30));
        var renovado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id],
            new RenovarContratoAccesoCommand(asignada, hoy.AddDays(90), await VersionAsync(asignada)));
        renovado.EsExitoso.Should().BeTrue(Codigo(renovado));
        var filas = await FilasAsync();
        filas.Single(c => c.Id == general).FechaFin.Should().Be(hoy.AddDays(90));
        var corta = filas.Single(c => c.Id == asignada);
        corta.FechaInicio.Should().Be(hoy.AddDays(1));
        corta.FechaFin.Should().Be(hoy.AddDays(15));
        corta.FinComun.Should().Be(hoy.AddDays(90));
        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.AcotaPeriodoEnContratoGeneral(),
            "B032: hay periodos propios que se perderían al revertir.");
        await using var otro = ContextoDeSiembra(_otro.Id);
        (await otro.ContratosAcceso.AnyAsync(c => c.ContratoGeneralId == general)).Should().BeFalse();
    }

    [Fact]
    public async Task Cambiar_el_contrato_general_cambia_a_todas_sus_Empresas_contratistas()
    {
        var e = await SembrarEscenarioAsync();
        var hoy = DiaDeNegocio.Hoy();
        var general = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { FechaFin = hoy.AddDays(30), ComoContratoGeneral = true })).Valor;
        var asignada = (await DarDeAltaAsync(Alta(e, e.Ebro) with { AsignarAContratoGeneralId = general })).Valor;

        var actualizado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new ActualizarContratoAccesoCommand(
            general, hoy.AddDays(60), CambioNotasContrato.Fijar("Solo de Moncayo"), await VersionAsync(general)));
        actualizado.EsExitoso.Should().BeTrue(Codigo(actualizado));
        (await FilasAsync()).Should().OnlyContain(c => c.FechaFin == hoy.AddDays(60));
        (await FilasAsync()).Single(c => c.Id == asignada).Notas.Should().BeNull("las notas son de cada Empresa contratista");

        // Vale desde cualquiera de sus filas, no solo desde la primera.
        var fijado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new FijarCondicionesContratoAccesoCommand(asignada,
            new CondicionesContratoAccesoDatos(CupoTrabajadores: 5, MotivoCupo: "Aforo", CupoTrabajadoresSubcontratista: 2),
            await VersionAsync(asignada))
        { FijaNombre = true, Nombre = "Mantenimiento" });
        fijado.EsExitoso.Should().BeTrue(Codigo(fijado));
        (await FilasAsync()).Should().OnlyContain(c =>
            c.CupoTrabajadores == 5 && c.CupoTrabajadoresSubcontratista == 2 && c.Nombre == "Mantenimiento");

        var renovado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id],
            new RenovarContratoAccesoCommand(general, hoy.AddDays(90), await VersionAsync(general)));
        renovado.EsExitoso.Should().BeTrue(Codigo(renovado));
        (await FilasAsync()).Should().HaveCount(2).And.OnlyContain(c => c.FechaFin == hoy.AddDays(90));
    }

    [Fact]
    public async Task Renovar_el_contrato_general_hasta_solaparse_con_el_siguiente_se_rechaza_sin_cambiar_nada()
    {
        var e = await SembrarEscenarioAsync();
        var hoy = DiaDeNegocio.Hoy();
        var general = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { FechaFin = hoy.AddDays(30), ComoContratoGeneral = true })).Valor;
        var siguiente = await DarDeAltaAsync(Alta(e, e.Ebro) with { FechaInicio = hoy.AddDays(31), ComoContratoGeneral = true });
        siguiente.EsExitoso.Should().BeTrue(Codigo(siguiente));

        var renovado = await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id],
            new RenovarContratoAccesoCommand(general, hoy.AddDays(60), await VersionAsync(general)));

        renovado.Error.Codigo.Should().Be(ContratoAccesoErrores.GeneralYaExiste.Codigo);
        (await FilasAsync()).Single(c => c.Id == general).FechaFin.Should().Be(hoy.AddDays(30));
    }

    [Fact]
    public async Task El_segundo_contrato_en_el_mismo_Centro_necesita_nombre_y_no_lo_puede_perder()
    {
        var e = await SembrarEscenarioAsync();
        (await DarDeAltaAsync(Alta(e, e.Moncayo))).EsExitoso.Should().BeTrue();
        (await DarDeAltaAsync(Alta(e, e.Moncayo))).Error.Codigo.Should().Be(ContratoAccesoErrores.NombreObligatorio.Codigo);
        var segundo = await DarDeAltaAsync(Alta(e, e.Moncayo) with { Nombre = "Cubiertas" });
        segundo.EsExitoso.Should().BeTrue(Codigo(segundo));

        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new FijarCondicionesContratoAccesoCommand(segundo.Valor,
            new CondicionesContratoAccesoDatos(), await VersionAsync(segundo.Valor))
        { FijaNombre = true }))
            .Error.Codigo.Should().Be(ContratoAccesoErrores.NombreObligatorio.Codigo);
        (await FilasAsync()).Single(c => c.Id == segundo.Valor).Nombre.Should().Be("Cubiertas");
    }

    [Fact]
    public async Task El_contrato_general_no_pierde_el_nombre_si_otra_de_sus_Empresas_contratistas_lo_necesita()
    {
        var e = await SembrarEscenarioAsync();
        var general = (await DarDeAltaAsync(Alta(e, e.Moncayo) with { Nombre = "Mantenimiento", ComoContratoGeneral = true })).Valor;
        (await DarDeAltaAsync(Alta(e, e.Ebro) with { AsignarAContratoGeneralId = general })).EsExitoso.Should().BeTrue();
        var propio = await DarDeAltaAsync(Alta(e, e.Ebro) with { Nombre = "Cubiertas" });
        propio.EsExitoso.Should().BeTrue(Codigo(propio));

        // Moncayo solo tiene este contrato, pero Ebro tiene además uno propio en el mismo Centro.
        (await EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], new FijarCondicionesContratoAccesoCommand(general,
            new CondicionesContratoAccesoDatos(), await VersionAsync(general))
        { FijaNombre = true }))
            .Error.Codigo.Should().Be(ContratoAccesoErrores.NombreObligatorio.Codigo);
        (await FilasAsync()).Where(c => c.ContratoGeneralId == general).Should().OnlyContain(c => c.Nombre == "Mantenimiento");
    }

    [Fact]
    public async Task Los_requisitos_del_alta_se_guardan_con_el_contrato_o_no_hay_contrato()
    {
        var e = await SembrarEscenarioAsync();
        var (legal, convenio, otro) = await SembrarRequisitosAsync(e.Centro);

        // El primer cambio ya está guardado en la transacción cuando se rechaza el segundo.
        var rechazada = await DarDeAltaAsync(Alta(e, e.Moncayo) with
        {
            Requisitos = new()
            {
                NoExigidos = [new(convenio, "No usará la máquina", "Ana Ruiz")],
                Cambiados = [new(legal, Obligatorio: false)],
            },
        });
        rechazada.Error.Codigo.Should().Be("ContratoAcceso.RequisitoExigidoPorLey");
        (await DarDeAltaAsync(Alta(e, e.Moncayo) with { Requisitos = new() { NoExigidos = [new(legal, "Motivo", "Ana Ruiz")] } }))
            .Error.Codigo.Should().Be("ContratoAcceso.RequisitoExigidoPorLey");
        await using (var db = ContextoDeSiembra(_tce.Id))
        {
            (await db.ContratosAcceso.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
            (await db.ExcepcionesRequisito.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        }

        var alta = await DarDeAltaAsync(Alta(e, e.Moncayo) with
        {
            Requisitos = new()
            {
                NoExigidos = [new(convenio, "No usará la máquina", "Ana Ruiz")],
                Cambiados = [new(otro, Obligatorio: false)],
            },
        });
        alta.EsExitoso.Should().BeTrue(Codigo(alta));
        await using var lectura = ContextoDeSiembra(_tce.Id);
        var excepcion = await lectura.ExcepcionesRequisito.SingleAsync();
        (excepcion.ContratoAccesoId, excepcion.Motivo, excepcion.AutorizadoPorNombre)
            .Should().Be((alta.Valor, "No usará la máquina", "Ana Ruiz"));
        excepcion.AutorizadoPorCargo.Should().BeNull();
        excepcion.DocumentoRespaldoId.Should().BeNull();
        (await lectura.AjustesRequisitoContrato.SingleAsync()).ContratoAccesoId.Should().Be(alta.Valor);

        // La ranura anterior lee las dos columnas como obligatorias: no puede haber nulos. Y un documento inexistente no entra.
        (await EscalarAsync("""
            SELECT "DocumentoRespaldoId" = '00000000-0000-0000-0000-000000000000' AND "AutorizadoPorCargo" = 'Sin indicar'
                   AND "RespaldoReferenciadoId" IS NULL
              FROM public."ExcepcionesRequisito"
            """)).Should().Be(true);
        var inventado = () => EscalarAsync("""
            UPDATE public."ExcepcionesRequisito" SET "DocumentoRespaldoId" = gen_random_uuid() RETURNING true
            """);
        (await inventado.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23503");
    }

    [Fact]
    public async Task La_migracion_no_se_revierte_con_datos_nuevos_y_sin_ellos_va_y_vuelve()
    {
        const string anterior = "20261220002524_AnadeContinuacionSinAutorizacion";
        const string actual = "20261224095733_AnadeContratoGeneralYLimites";
        var e = await SembrarEscenarioAsync();
        var alta = Alta(e, e.Moncayo) with { Nombre = "Cubiertas" };
        var creado = await DarDeAltaAsync(alta);
        creado.EsExitoso.Should().BeTrue();
        await using var db = ContextoDeSiembra(_tce.Id);
        var migrador = db.GetService<IMigrator>();

        var quitarClave = () => migrador.MigrateAsync("20261229020900_ControlaGeneracionDeIdentidad");
        var error = (await quitarClave.Should().ThrowAsync<PostgresException>()).Which;
        (error.SqlState, error.ConstraintName).Should().Be((PostgresErrorCodes.CheckViolation, "CK_Reversion_SinOperacionAlta"));
        (await DarDeAltaAsync(alta)).Valor.Should().Be(creado.Valor);
        // Simular el alta de la versión anterior en esta base desechable y probar su propia guarda.
        (await db.Database.ExecuteSqlAsync($"""
            UPDATE public."ContratosAcceso" SET "OperacionAltaId" = NULL, "PosicionAlta" = NULL, "HuellaAlta" = NULL
             WHERE "Id" = {creado.Valor} AND "OperacionAltaId" = {alta.OperacionAltaId}
            """)).Should().Be(1);
        var revertir = () => migrador.MigrateAsync(anterior);
        (await revertir.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("revertir los perdería");

        await EscalarAsync("""UPDATE public."ContratosAcceso" SET "Nombre" = NULL RETURNING true""");
        await migrador.MigrateAsync(anterior);
        const string estado = """
            SELECT to_regprocedure('public.app_inbound_tec_limites_superados(uuid, uuid[])') IS NOT NULL
               AND EXISTS (SELECT 1 FROM information_schema.columns
                            WHERE table_name = 'ContratosAcceso' AND column_name = 'ContratoGeneralId')
               AND EXISTS (SELECT 1 FROM information_schema.columns
                            WHERE table_name = 'ExcepcionesRequisito' AND column_name = 'RespaldoReferenciadoId')
            """;
        (await EscalarAsync(estado)).Should().Be(false);
        (await EscalarAsync("""
            SELECT relforcerowsecurity FROM pg_class WHERE oid = 'public."ContratosAcceso"'::regclass
            """)).Should().Be(true, "la reversión deja la RLS como estaba");
        await migrador.MigrateAsync(actual);
        (await EscalarAsync(estado)).Should().Be(true);
        (await EscalarAsync("""SELECT count(*) = 1 FROM public."ContratosAcceso" """)).Should().Be(true);
    }

    private static CrearContratoAccesoCommand Alta(Escenario e, Guid contratista) =>
        new(e.Cliente, e.Centro, contratista, DiaDeNegocio.Hoy(), null, null, ContactoNombre: "Ana Pérez", ContactoCorreo: "ana@example.com");

    private Task<Result<Guid>> DarDeAltaAsync(CrearContratoAccesoCommand alta) =>
        EnviarComoAdministradorAsync(_tce.Id, [_tce.Id], alta);

    private static string Codigo(Result resultado) => resultado.EsFallido ? resultado.Error.Codigo : string.Empty;

    private async Task<Escenario> SembrarEscenarioAsync()
    {
        var cliente = Empresa.CrearComoCliente("Cliente empresarial del Centro", "B10380186", false, null, null);
        var moncayo = Empresa.CrearComoContraparte("Montajes Moncayo S.L.", "B10380194");
        var ebro = Empresa.CrearComoContraparte("Cubiertas del Ebro S.L.", "B10380202");
        var centro = new Centro(cliente.Id, cliente.Id, "Nave norte");
        await using (var db = ContextoDeSiembra(_tce.Id))
        {
            db.Empresas.AddRange(cliente, moncayo, ebro);
            db.Centros.Add(centro);
            // La prueba baja a un esquema anterior a ViaDeAltaCentro.
            db.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
            await db.SaveChangesAsync();
        }
        await SembrarLineaAsync(_tce.Id, dadaDeBaja: false);
        return new(cliente.Id, centro.Id, moncayo.Id, ebro.Id);
    }

    private async Task<(Guid Legal, Guid Convenio, Guid Otro)> SembrarRequisitosAsync(Guid centro)
    {
        var atributos = new AtributosRequisito(OrigenRequisito.Convenio, ModoVigenciaRequisito.LaPoneElDocumento, null, null,
            BloqueaAcceso: true, Criterio: null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [],
            AmbitoDocumentoRequisito.GeneralTec);
        await using var db = ContextoDeSiembra(_tce.Id);
        var legal = new TipoDocumento("Formación en prevención", null, false, 0, AmbitoAplicacion.Trabajador);
        var convenio = new TipoDocumento("Formación del puesto", null, false, 1, AmbitoAplicacion.Trabajador);
        var otro = new TipoDocumento("Carné de operador", null, false, 2, AmbitoAplicacion.Trabajador);
        var n1 = new RequisitoBase("alta-n1", "Base N1", "Norma", NivelExigencia.N1);
        var n2 = new RequisitoBase("alta-n2", "Base N2", "Convenio", NivelExigencia.N2);
        var n2Otro = new RequisitoBase("alta-n2-otro", "Otra base N2", "Convenio", NivelExigencia.N2);
        db.TiposDocumento.AddRange(legal, convenio, otro);
        db.CatalogoRequisitosBase.AddRange(n1, n2, n2Otro);
        await db.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        plantilla.AnadirRequisito(legal, n1, atributos with { Origen = OrigenRequisito.LegalN1 });
        plantilla.AnadirRequisito(convenio, n2, atributos);
        plantilla.AnadirRequisito(otro, n2Otro, atributos);
        db.PlantillasRequisitos.Add(plantilla);
        await db.SaveChangesAsync();
        return (legal.Id, convenio.Id, otro.Id);
    }

    private async Task<List<ContratoAcceso>> FilasAsync()
    {
        await using var db = ContextoDeSiembra(_tce.Id);
        return await db.ContratosAcceso.AsNoTracking().ToListAsync();
    }

    private async Task<Guid> VersionAsync(Guid contrato) => (await FilasAsync()).Single(c => c.Id == contrato).Version;

    private async Task<object?> EscalarAsync(string sql)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(sql, conexion);
        return await orden.ExecuteScalarAsync();
    }
}
