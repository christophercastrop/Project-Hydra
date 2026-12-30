using System.Data;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// El Tenant TCE da de alta, corrige y asigna Trabajadores del Tenant TEC, bajo <c>cae_app_runtime</c> con contexto firmado y
/// llamando a la base sin pasar por la pantalla ni por el comando (Chris, 2026-12-24, R1 a R5).
/// <para>
/// TCE tiene los contratos A y B en un Centro y C en otro, los tres con TEC, y uno más con OTRO_TEC. OTRO_TCE tiene el suyo con
/// TEC. Ana está Confirmada en A, Luis espera confirmación en A y Eva no tiene relación con TCE.
/// </para>
/// </summary>
public partial class EscrituraTrabajadoresPorTceBajoRuntimeTests : IAsyncLifetime
{
    private const string DniAna = "12345678Z";
    private const string DniLuis = "00000000T";
    private const string DniEva = "00000001R";
    private const string DniLibre = "00000002W";
    private const string Nie = "X1234567L";

    private static readonly ViaDeRegistro Normal = new(TipoViaAccesoAuditoria.Normal, null);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTec = new("Tenant de otra Empresa contratista");
    private readonly Guid _gestorTce = Guid.NewGuid();
    private readonly Guid _gestorOtroTce = Guid.NewGuid();
    private readonly Guid _adminTec = Guid.NewGuid();
    private readonly Guid _adminOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private Guid _a, _b, _c, _conOtroTec, _deOtroTce;
    private Guid _ana, _luis, _eva;
    private Guid _anaEnA, _luisEnA;
    private string _siembra = "";

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _otroTce, _tec, _otroTec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _gestorTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _gestorOtroTce, _otroTce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _adminTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _adminOtroTec, _otroTec.Id, roles[Roles.Administrador]);

            var propia = new Empresa("Cliente empresarial propia", "B10380186");
            var contratista = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            var otra = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
            contexto.Empresas.AddRange(propia, contratista, otra);
            var norte = new Centro(propia.Id, propia.Id, "Centro norte");
            var sur = new Centro(propia.Id, propia.Id, "Centro sur");
            contexto.Centros.AddRange(norte, sur);
            // La prueba baja a un esquema anterior a ViaDeAltaCentro.
            foreach (var centro in new[] { norte, sur })
                contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();

            ContratoAcceso Contrato(Guid centro, Guid empresa, Guid tenantTec)
            {
                var contrato = ContratoAcceso.Crear(propia.Id, centro, empresa, _hoy.AddDays(-10), null, null);
                contrato.VincularTenantContratista(tenantTec);
                contexto.ContratosAcceso.Add(contrato);
                return contrato;
            }

            _a = Contrato(norte.Id, contratista.Id, _tec.Id).Id;
            _b = Contrato(norte.Id, contratista.Id, _tec.Id).Id;
            _c = Contrato(sur.Id, contratista.Id, _tec.Id).Id;
            _conOtroTec = Contrato(sur.Id, otra.Id, _otroTec.Id).Id;
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_otroTce.Id))
        {
            var propia = new Empresa("Empresa propia de OTRO_TCE", "B10380210");
            var contratista = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratista);
            var centro = new Centro(propia.Id, propia.Id, "Centro de OTRO_TCE");
            contexto.Centros.Add(centro);
            contexto.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratista.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            _deOtroTce = contrato.Id;
        }

        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var ana = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", DniAna);
            var luis = Trabajador.DeEmpresa(propia.Id, "Luis", "García", DniLuis);
            var eva = Trabajador.DeEmpresa(propia.Id, "Eva", "Ruiz", DniEva);
            contexto.Trabajadores.AddRange(ana, luis, eva);
            await contexto.SaveChangesAsync();
            (_ana, _luis, _eva) = (ana.Id, luis.Id, eva.Id);
            contexto.Documentos.Add(Documento.DeTrabajador(_ana, tipo.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf"));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_otroTec.Id))
        {
            contexto.Empresas.Add(new Empresa("Otra Empresa contratista", "B10380202"));
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_otroTec.Id, _adminOtroTec))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_adminOtroTec, "v1", DateTime.UtcNow));
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _adminOtroTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        var centroA = await EscalarAsync<Guid>("""SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @a""", ("a", _a));
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_adminTec, "v1", DateTime.UtcNow));
            contexto.ConfirmacionesTenantTce.AddRange(
                ConfirmacionTenantTce.Confirmar(_tce.Id, _adminTec, DateTime.UtcNow),
                ConfirmacionTenantTce.Confirmar(_otroTce.Id, _adminTec, DateTime.UtcNow));
            var ana = AsignacionTrabajadorContratoAcceso.Asignar(_tce.Id, _a, centroA, _ana, _adminTec, DateTime.UtcNow);
            var luis = AsignacionTrabajadorContratoAcceso.Asignar(_tce.Id, _a, centroA, _luis, _adminTec, DateTime.UtcNow);
            contexto.AsignacionesTrabajadorContratoAcceso.AddRange(ana, luis);
            await contexto.SaveChangesAsync();
            (_anaEnA, _luisEnA) = (ana.Id, luis.Id);
        }

        (await DecidirAsync(_anaEnA, confirmar: true)).Should().Be("Confirmada", "control de la siembra");
        _siembra = await FotoAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    // ---- Alta ----

    [Fact]
    public async Task El_alta_con_destino_queda_asignada_y_registrada_en_los_dos_Tenants_sin_cruzar_datos_ni_personas()
    {
        await EjecutarAsync("""DELETE FROM public."RecalculosPendientes" """);
        var id = Guid.CreateVersion7();
        var destino = Destino(_a);

        (await AltaAsync(_a, id, Datos(DniLibre, "Encofrador"), [destino])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado);

        (await EscalarAsync<Guid>("""SELECT "TenantId" FROM public."Trabajadores" WHERE "Id" = @id""", ("id", id))).Should().Be(_tec.Id,
            "el Trabajador es del Tenant TEC, lo dé de alta quien lo dé");
        (await EscalarAsync<string>(
            """SELECT "Estado" || ' ' || "AsignadaPorTenantTce" || ' ' || "AsignadaPorUsuarioId" FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = @id""",
            ("id", destino.AsignacionId))).Should().Be($"Confirmada true {Guid.Empty}");
        (await ContarAsync("""public."AltasTrabajadorPorTce" WHERE "TrabajadorId" = @id AND "TenantTceId" = @tce AND "TenantId" = @tec""",
            ("id", id), ("tce", _tce.Id), ("tec", _tec.Id))).Should().Be(1);
        (await ContarAsync("""public."RecalculosPendientes" WHERE "TenantId" = @tec""", ("tec", _tec.Id))).Should().BeGreaterThanOrEqualTo(2,
            "el Trabajador y su Empresa se recalculan aunque el cambio no pase por EF");

        var delTec = await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionAltaPorCliente);
        delTec.Should().ContainSingle();
        delTec[0].Usuario.Should().BeNull("el Tenant TEC no sabe qué persona fue");
        delTec[0].Via.Should().Be("Desconocida");
        delTec[0].Despues.Should().Contain(DniLibre).And.NotContain(_gestorTce.ToString());
        var delTce = await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionAltaPorCliente);
        delTce.Should().ContainSingle();
        delTce[0].Usuario.Should().Be(_gestorTce);
        delTce[0].Via.Should().Be("Normal");
        (delTce[0].Antes + delTce[0].Despues).Should().NotContain(DniLibre).And.NotContain("Marta").And.NotContain("Encofrador");
        delTce[0].Despues.Should().Contain("Dni", "dice qué campos cambiaron, no sus valores");
        foreach (var tenant in new[] { _tec.Id, _tce.Id })
        {
            var confirmada = (await RegistrosAsync(tenant, RegistroAuditoria.AccionAsignacionConfirmada)).Where(r => r.Entidad != _anaEnA)
                .Should().ContainSingle("una fila por asignación en cada Tenant; la de Ana es de la siembra").Subject;
            confirmada.Entidad.Should().Be(destino.AsignacionId);
            confirmada.Usuario.Should().Be(tenant == _tce.Id ? _gestorTce : null);
        }

        await using var tec = Contexto(_tec.Id, _adminTec);
        (await tec.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM public."AspNetUsers" WHERE "Id" = {_gestorTce}""").ToListAsync())
            .Single().Should().Be(0, "el registro no abre al Tenant TEC la cuenta de quien escribió");
    }

    [Fact]
    public async Task El_alta_sin_destino_la_ve_y_la_corrige_ese_Tenant_TCE_y_ningun_otro()
    {
        var id = Guid.CreateVersion7();
        (await AltaAsync(_a, id, Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado);

        var fila = (await LeerAsync(_a)).Single(t => t.TrabajadorId == id);
        (fila.Dni, fila.Estado, fila.Corregible).Should().Be((DniLibre, null, true));
        (await LeerAsync(_b)).Should().NotContain(t => t.TrabajadorId == id, "la relación nació en el contrato A");
        (await LeerAsync(_deOtroTce, _otroTce.Id, _gestorOtroTce)).Should().BeEmpty();
        (await CorregirAsync(_deOtroTce, id, fila.Version!.Value, Datos(DniLibre, "Otro"), [], _otroTce.Id, _gestorOtroTce))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);

        (await CorregirAsync(_a, id, fila.Version!.Value, Datos(DniLibre, "Gruista"), []))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
    }

    [Fact]
    public async Task Repetir_el_alta_con_el_mismo_Id_no_la_duplica_y_con_otros_datos_no_dice_nada()
    {
        var id = Guid.CreateVersion7();
        var destino = Destino(_a);
        await AltaAsync(_a, id, Datos(DniLibre), [destino]);

        (await AltaAsync(_a, id, Datos(DniLibre), [destino])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado);
        (await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionAltaPorCliente)).Should().ContainSingle("la repetición no escribe");
        (await AltaAsync(_a, id, Datos("00000003A"), [destino])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await AltaAsync(_a, _eva, new DatosTrabajadorContratista("Eva", "Ruiz", DniEva, null), []))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada, "el Id de un Trabajador ajeno no se confirma");
    }

    // ---- Contratos que no admiten escritura ----

    [Theory]
    [InlineData("Suspendido")]
    [InlineData("Finalizado")]
    [InlineData("Cancelado")]
    [InlineData("Rechazado")]
    [InlineData("Vencido")]
    [InlineData("Futuro")]
    [InlineData("Eliminado")]
    [InlineData("Con cierre real")]
    [InlineData("Participación retirada")]
    [InlineData("Participación eliminada")]
    [InlineData("Participación con retirada futura")]
    [InlineData("Participación con alta futura")]
    [InlineData("Consentimiento revocado")]
    [InlineData("Par rechazado")]
    [InlineData("Línea no vigente")]
    public async Task Un_contrato_que_no_admite_escritura_niega_el_alta_y_la_correccion(string caso)
    {
        var version = await VersionAsync(_ana);
        switch (caso)
        {
            case "Suspendido":
            case "Finalizado":
                await using (var contexto = Contexto(_tce.Id))
                {
                    var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _a);
                    if (caso == "Suspendido")
                        contrato.Suspender();
                    else
                        contrato.Finalizar(_hoy, _hoy);
                    await contexto.SaveChangesAsync();
                }
                break;
            case "Cancelado":
            case "Rechazado":
                (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "Estado" = @estado WHERE "Id" = @a""", ("estado", caso), ("a", _a)))
                    .Should().Be(1);
                break;
            case "Vencido":
                (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "FechaFin" = @ayer WHERE "Id" = @a""", ("ayer", _hoy.AddDays(-1)), ("a", _a)))
                    .Should().Be(1);
                break;
            case "Futuro":
                (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "FechaInicio" = @inicio WHERE "Id" = @a""", ("inicio", _hoy.AddDays(5)), ("a", _a)))
                    .Should().Be(1);
                break;
            case "Eliminado":
                (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "EstaEliminado" = true WHERE "Id" = @a""", ("a", _a))).Should().Be(1);
                break;
            case "Con cierre real":
                (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "FechaCierreReal" = @hoy WHERE "Id" = @a""", ("hoy", _hoy), ("a", _a)))
                    .Should().Be(1);
                break;
            case "Participación eliminada":
                (await EjecutarAsync("""UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "ContratoAccesoId" = @a""", ("a", _a)))
                    .Should().Be(1);
                break;
            case "Participación retirada":
            case "Participación con retirada futura":
                var fecha = caso == "Participación retirada" ? _hoy : _hoy.AddDays(5);
                (await EjecutarAsync(
                    """
                    UPDATE public."ParticipacionesContratoAcceso"
                       SET "Estado" = 'Retirada', "FechaRetirada" = @fecha, "RetiradaPorUsuarioId" = @usuario, "RetiradaEnUtc" = now()
                     WHERE "ContratoAccesoId" = @a AND "Estado" = 'Activa'
                    """, ("fecha", fecha), ("usuario", _gestorTce), ("a", _a))).Should().Be(1);
                break;
            case "Participación con alta futura":
                (await EjecutarAsync(
                    """UPDATE public."ParticipacionesContratoAcceso" SET "FechaAlta" = @fecha WHERE "ContratoAccesoId" = @a AND "Estado" = 'Activa'""",
                    ("fecha", _hoy.AddDays(5)), ("a", _a))).Should().Be(1);
                break;
            case "Consentimiento revocado":
                await using (var contexto = Contexto(_tec.Id, _adminTec))
                {
                    (await contexto.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_adminTec, DateTime.UtcNow);
                    await contexto.SaveChangesAsync();
                }
                break;
            case "Par rechazado":
                await using (var contexto = Contexto(_tec.Id, _adminTec))
                {
                    var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.TenantTceId == _tce.Id);
                    var rechazo = vigente.CambiarDecision(_adminTec, DateTime.UtcNow);
                    await contexto.SaveChangesAsync();
                    contexto.ConfirmacionesTenantTce.Add(rechazo);
                    await contexto.SaveChangesAsync();
                }
                break;
            case "Línea no vigente":
                (await EjecutarAsync("""UPDATE public."ProductosContratados" SET "EstaEliminado" = true WHERE "TenantId" = @tce""", ("tce", _tce.Id)))
                    .Should().Be(1);
                break;
        }

        var esperada = caso == "Línea no vigente" ? RespuestaEscrituraTrabajador.Denegado : RespuestaEscrituraTrabajador.NoEncontrada;
        var nuevo = Guid.CreateVersion7();
        (await AltaAsync(_a, nuevo, Datos(DniLibre), [])).Respuesta.Should().Be(esperada);
        (await AltaAsync(_a, nuevo, Datos(DniLibre), [Destino(_a)])).Respuesta.Should().Be(esperada);
        (await CorregirAsync(_a, _ana, version, Datos(Nie), [])).Respuesta.Should().Be(esperada);
        if (caso is not ("Consentimiento revocado" or "Par rechazado" or "Línea no vigente"))
        {
            // Un contrato vivo no arrastra a otro cerrado: basta un destino que no admite para no guardar nada.
            (await AltaAsync(_b, nuevo, Datos(DniLibre), [Destino(_b), Destino(_a)])).Respuesta.Should().Be(esperada);
        }

        await NadaCambiaAsync();
    }

    [Fact]
    public async Task Los_contratos_de_otro_Tenant_TCE_o_de_dos_Empresas_contratistas_a_la_vez_no_valen()
    {
        var version = await VersionAsync(_ana);
        var nuevo = Guid.CreateVersion7();

        (await AltaAsync(_deOtroTce, nuevo, Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await AltaAsync(_a, nuevo, Datos(DniLibre), [Destino(_a), Destino(_deOtroTce)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await AltaAsync(_a, nuevo, Datos(DniLibre), [Destino(_a), Destino(_conOtroTec)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await CorregirAsync(_deOtroTce, _ana, version, Datos(Nie), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await CorregirAsync(_conOtroTec, _ana, version, Datos(Nie), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        // El propio Tenant TEC, con su contexto, tampoco escribe por aquí: el contrato no es suyo.
        (await CorregirAsync(_a, _ana, version, Datos(Nie), [], _tec.Id, _adminTec)).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Denegado,
            "TEC no tiene la línea Inbound");

        await NadaCambiaAsync();
        (await AltaAsync(_conOtroTec, nuevo, Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado,
            "control: ese contrato, solo, sí admite el alta");
    }

    // ---- Qué Trabajadores ----

    [Fact]
    public async Task Un_Trabajador_sin_relacion_de_baja_anonimizado_o_que_no_es_de_la_Empresa_propia_no_se_corrige_ni_se_asigna()
    {
        (await CorregirAsync(_a, _eva, await VersionAsync(_eva), new("Eva", "Ruiz", DniEva, "X"), [Destino(_a)]))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada, "Eva no tiene relación con TCE");

        async Task NiegaAsync(string cambio, string deshacer)
        {
            (await EjecutarAsync($"""UPDATE public."Trabajadores" SET {cambio} WHERE "Id" = @ana""", ("ana", _ana))).Should().Be(1);
            (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Datos(Nie), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada, cambio);
            (await EjecutarAsync($"""UPDATE public."Trabajadores" SET {deshacer} WHERE "Id" = @ana""", ("ana", _ana))).Should().Be(1);
        }

        await NiegaAsync("\"EstaEliminado\" = true", "\"EstaEliminado\" = false");
        await NiegaAsync("\"AnonimizadoEnUtc\" = now()", "\"AnonimizadoEnUtc\" = NULL");
        await EjecutarAsync("""UPDATE public."Empresas" SET "EsPropia" = false WHERE "TenantId" = @tec""", ("tec", _tec.Id));
        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Datos(Nie), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
    }

    [Fact]
    public async Task Una_asignacion_por_confirmar_deja_corregir_pero_no_sirve_de_puente_y_rechazada_no_deja_nada()
    {
        var fila = (await LeerAsync(_a)).Single(t => t.TrabajadorId == _luis);
        (fila.Dni, fila.Estado, fila.Corregible).Should().Be((DniLuis, "PendienteDeConfirmar", true));
        var luis = new DatosTrabajadorContratista("Luis", "García", DniLuis, "Soldador");

        (await CorregirAsync(_a, _luis, fila.Version!.Value, luis, [Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        var corregida = await CorregirAsync(_a, _luis, fila.Version!.Value, luis, [Destino(_a)]);
        corregida.Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
        corregida.ContratosPorConfirmar.Should().Equal([_a], "corregir la ficha no confirma lo que asignó la Empresa contratista");
        (await EstadoAsync(_luisEnA)).Should().Be("PendienteDeConfirmar");

        (await DecidirAsync(_luisEnA, confirmar: false)).Should().Be("Rechazada");
        var rechazada = (await LeerAsync(_a)).Single(t => t.TrabajadorId == _luis);
        (rechazada.Dni, rechazada.Puesto, rechazada.Version, rechazada.Corregible).Should().Be((null, null, null, false),
            "lo que no se puede corregir llega sin puesto ni versión");
        (await CorregirAsync(_a, _luis, await VersionAsync(_luis), luis with { Puesto = "Otro" }, []))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
    }

    [Fact]
    public async Task Lo_que_retira_la_Empresa_contratista_de_un_contrato_solo_lo_repone_ella_y_no_afecta_a_otro_contrato()
    {
        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana(), [Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
        await RetirarAsync(_anaEnA);

        (await LeerAsync(_a)).Should().NotContain(t => t.TrabajadorId == _ana);
        var version = await VersionAsync(_ana);
        var trasRetirar = await FotoAsync();
        (await CorregirAsync(_a, _ana, version, Ana("Gruista"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await CorregirAsync(_b, _ana, version, Ana("Gruista"), [Destino(_a)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada,
            "R3: ni por otro contrato se vuelve a asignar al retirado");
        await NadaCambiaAsync(foto: trasRetirar);

        (await CorregirAsync(_b, _ana, version, Ana("Gruista"), [Destino(_c)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido,
            "R4: la retirada vale para ese contrato, no para el Centro");
    }

    [Fact]
    public async Task Un_alta_propia_deja_de_dar_acceso_en_cuanto_la_Empresa_contratista_retira_la_asignacion()
    {
        var id = Guid.CreateVersion7();
        await AltaAsync(_a, id, Datos(DniLibre), []);
        var enB = Destino(_b);
        (await CorregirAsync(_a, id, await VersionAsync(id), Datos(DniLibre), [enB])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);

        await RetirarAsync(enB.AsignacionId);

        (await LeerAsync(_a)).Should().NotContain(t => t.TrabajadorId == id);
        (await LeerAsync(_b)).Should().NotContain(t => t.TrabajadorId == id);
        foreach (var contrato in new[] { _a, _b })
            (await CorregirAsync(contrato, id, await VersionAsync(id), Datos(DniLibre, "Otro"), [Destino(contrato)]))
                .Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
    }

    [Fact]
    public async Task Con_el_contrato_finalizado_el_DNI_solo_sale_de_lo_confirmado_y_no_se_corrige_nada()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            (await contexto.ContratosAcceso.SingleAsync(c => c.Id == _a)).Finalizar(_hoy, _hoy);
            await contexto.SaveChangesAsync();
        }

        var filas = await LeerAsync(_a);

        var ana = filas.Single(t => t.TrabajadorId == _ana);
        (ana.Dni, ana.Estado, ana.Version, ana.Corregible).Should().Be((DniAna, "Confirmada", null, false));
        var luis = filas.Single(t => t.TrabajadorId == _luis);
        (luis.Dni, luis.Estado, luis.Puesto, luis.Version, luis.Corregible).Should().Be((null, "PendienteDeConfirmar", null, null, false),
            "sin poder corregirlo, el DNI de quien espera confirmación no sale");
    }

    [Fact]
    public async Task Con_el_consentimiento_revocado_la_lectura_no_devuelve_ningun_Trabajador()
    {
        (await LeerAsync(_a)).Should().HaveCount(2, "control: Ana y Luis");
        await using (var contexto = Contexto(_tec.Id, _adminTec))
        {
            (await contexto.ConsentimientosLecturaDocumental.SingleAsync()).Revocar(_adminTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        (await LeerAsync(_a)).Should().BeEmpty();
    }

    // ---- Corrección ----

    [Fact]
    public async Task Cambiar_de_DNI_a_NIE_y_volver_conserva_la_ficha_y_deja_los_numeros_solo_en_el_registro_del_Tenant_TEC()
    {
        await EjecutarAsync("""UPDATE public."Trabajadores" SET "MarcaExtranjeroCobrable" = true WHERE "Id" = @ana""", ("ana", _ana));
        var trabajadores = await ContarAsync("""public."Trabajadores" """);

        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana() with { Dni = Nie }, [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);

        (await ContarAsync("""public."Trabajadores" """)).Should().Be(trabajadores);
        (await ContarAsync("""public."Trabajadores" WHERE "Id" = @ana AND "Dni" = @nie AND "MarcaExtranjeroCobrable" IS NULL""", ("ana", _ana), ("nie", Nie)))
            .Should().Be(1);
        (await ContarAsync("""public."Documentos" WHERE "TrabajadorId" = @ana""", ("ana", _ana))).Should().Be(1);
        (await EstadoAsync(_anaEnA)).Should().Be("Confirmada");
        var delTec = (await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Should().ContainSingle().Subject;
        delTec.Antes.Should().Contain(DniAna);
        delTec.Despues.Should().Contain(Nie);
        var delTce = (await RegistrosAsync(_tce.Id, RegistroAuditoria.AccionCorreccionPorCliente)).Should().ContainSingle().Subject;
        (delTce.Antes + delTce.Despues).Should().NotContain(DniAna).And.NotContain(Nie);

        (await CorregirAsync(_a, _ana, await VersionAsync(_ana), Ana(), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);

        // Al anonimizar, el registro del Tenant TEC pierde también lo que escribió el Tenant TCE.
        await using (var contexto = Contexto(_tec.Id))
        {
            (await contexto.Trabajadores.SingleAsync(t => t.Id == _ana)).Anonimizar(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }
        await using (var contexto = Contexto(_tec.Id, _adminTec))
            (await contexto.Database.SqlQuery<int>($"""SELECT public.app_enmascarar_auditoria_de_trabajador_anonimizado({_ana}) AS "Value" """).ToListAsync())
                .Single().Should().BeGreaterThan(0);
        foreach (var registro in await RegistrosAsync(_tec.Id, RegistroAuditoria.AccionCorreccionPorCliente))
            (registro.Antes + registro.Despues).Should().NotContain(DniAna).And.NotContain(Nie);
    }

    [Fact]
    public async Task Una_version_antigua_no_pisa_el_cambio_y_guardar_lo_mismo_no_escribe()
    {
        var version = await VersionAsync(_ana);
        (await CorregirAsync(_a, _ana, version, Ana(), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.SinCambios);
        (await CorregirAsync(_a, _ana, version, Ana(), [Destino(_a)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.SinCambios);
        await NadaCambiaAsync();

        (await CorregirAsync(_a, _ana, version, Ana("Gruista"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido);
        (await CorregirAsync(_a, _ana, version, Ana("Soldador"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Conflicto);
        (await EscalarAsync<string>("""SELECT "Puesto" FROM public."Trabajadores" WHERE "Id" = @ana""", ("ana", _ana))).Should().Be("Gruista");
    }

    // ---- DNI de otro Trabajador y límite de intentos ----

    [Fact]
    public async Task El_DNI_de_otro_Trabajador_no_guarda_nada_se_registra_sin_el_y_agota_el_limite_por_igual()
    {
        (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniEva), [Destino(_a)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.DniExistente);
        var version = await VersionAsync(_ana);
        (await CorregirAsync(_a, _ana, version, Ana() with { Dni = DniEva }, [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.DniExistente);
        await NadaCambiaAsync(noGuardados: 2);
        foreach (var tenant in new[] { _tce.Id, _tec.Id })
            foreach (var registro in await RegistrosAsync(tenant, RegistroAuditoria.AccionTrabajadorNoGuardado))
            {
                registro.Entidad.Should().Be(_a);
                registro.Despues.Should().Contain("DniExistente").And.NotContain(DniEva).And.NotContain(_eva.ToString()).And.NotContain(_ana.ToString());
                registro.Usuario.Should().Be(tenant == _tce.Id ? _gestorTce : null);
            }

        for (var i = 0; i < 8; i++)
            (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniEva), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.DniExistente);

        (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniEva), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.LimiteDeIntentos);
        (await AltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.LimiteDeIntentos,
            "agotado el límite, la respuesta no distingue un DNI libre de uno que existe");
        (await CorregirAsync(_a, _ana, version, Ana() with { Dni = DniLibre }, [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.LimiteDeIntentos);
        (await CorregirAsync(_a, _ana, version, Ana("Gruista"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Corregido,
            "sin cambiar el DNI no se pregunta por ningún documento");
        (await AltaAsync(_deOtroTce, Guid.CreateVersion7(), Datos(DniLibre), [], _otroTce.Id, _gestorOtroTce))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado, "el límite de un Tenant TCE no afecta a otro");
    }

    [Fact]
    public async Task Con_el_limite_del_contrato_lleno_no_queda_ni_la_ficha_ni_la_asignacion()
    {
        await FijarCupoAsync(_a, 1);
        var nuevo = Guid.CreateVersion7();

        (await AltaAsync(_a, nuevo, Datos(DniLibre), [Destino(_a), Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.SuperaCupo);

        await NadaCambiaAsync(noGuardados: 1);
        (await AltaAsync(_a, nuevo, Datos(DniLibre), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado,
            "el límite impide asignar, no dar de alta");
    }

    [Fact]
    public async Task Con_el_limite_del_contrato_lleno_la_correccion_tampoco_queda_a_medias()
    {
        await FijarCupoAsync(_b, 1);
        (await AltaAsync(_b, Guid.CreateVersion7(), Datos("00000003A"), [Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.Creado);
        var version = await VersionAsync(_ana);
        var lleno = await FotoAsync();

        (await CorregirAsync(_a, _ana, version, Ana("Gruista"), [Destino(_c), Destino(_b)])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.SuperaCupo);
        await NadaCambiaAsync(noGuardados: 0, foto: lleno);

        (await CorregirAsync(_a, _ana, version, Ana() with { Dni = Nie }, [Destino(_c), Destino(_b)]))
            .Respuesta.Should().Be(RespuestaEscrituraTrabajador.SuperaCupo);
        await NadaCambiaAsync(noGuardados: 1, foto: lleno);
    }

    // ---- Accesos directos del runtime ----

    [Fact]
    public async Task El_runtime_no_escribe_por_fuera_de_las_dos_funciones()
    {
        await using (var tce = Contexto(_tce.Id, _gestorTce))
        {
            (await tce.Database.ExecuteSqlAsync($"""UPDATE public."Trabajadores" SET "Puesto" = 'X' WHERE "Id" = {_ana}"""))
                .Should().Be(0, "la RLS oculta al Tenant TCE las filas del Tenant TEC");
            await NiegaAsync(tce, $"""
                INSERT INTO public."Trabajadores" ("Id", "TenantId", "EmpresaId", "Nombre", "Apellidos", "Dni", "TipoContratacion", "CreadoEnUtc", "EstaEliminado", "Version")
                VALUES (gen_random_uuid(), {_tec.Id}, gen_random_uuid(), 'X', 'X', {DniLibre}, 0, now(), false, gen_random_uuid())
                """);
        }

        // El Tenant TEC tampoco puede atribuir al Tenant TCE una asignación o un alta que no hizo.
        await using (var tec = Contexto(_tec.Id, _adminTec))
        {
            await NiegaAsync(tec, $"""
                INSERT INTO public."AsignacionesTrabajadorContratoAcceso"
                       ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId", "TrabajadorId", "Estado", "AsignadaPorUsuarioId", "AsignadaPorTenantTce", "AsignadaEnUtc")
                SELECT gen_random_uuid(), "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId", {_eva}, 'PendienteDeConfirmar', {Guid.Empty}, true, now()
                  FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = {_anaEnA}
                """);
            await NiegaAsync(tec, $"""
                INSERT INTO public."AltasTrabajadorPorTce" ("Id", "TenantId", "TrabajadorId", "TenantTceId", "ContratoAccesoId", "CreadaEnUtc")
                VALUES (gen_random_uuid(), {_tec.Id}, {_eva}, {_tce.Id}, {_a}, now())
                """);
        }

        await using (var tce = Contexto(_tce.Id, _gestorTce))
        {
            await NiegaAsync(tce, $"SELECT public.app_inbound_tce_relacion_trabajador({_tce.Id}, {_tec.Id}, {_a}, {_ana})");
            await NiegaAsync(tce, $"SELECT public.app_inbound_tce_registrar({_tec.Id}, 'Trabajador', {_ana}, 'X', NULL, NULL, NULL, 'Normal', NULL)");
        }

        async Task NiegaAsync(CaeManagerDbContext contexto, FormattableString sql) =>
            (await Assert.ThrowsAsync<PostgresException>(() => contexto.Database.ExecuteSqlAsync(sql)))
                .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task La_procedencia_del_alta_y_de_la_asignacion_no_cambia_ni_para_el_propietario()
    {
        var id = Guid.CreateVersion7();
        var destino = Destino(_a);
        await AltaAsync(_a, id, Datos(DniLibre), [destino]);

        foreach (var sql in new[]
                 {
                     """UPDATE public."AltasTrabajadorPorTce" SET "CreadaEnUtc" = now()""",
                     $"""UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "AsignadaPorTenantTce" = false WHERE "Id" = '{destino.AsignacionId}'""",
                 })
            (await Assert.ThrowsAsync<PostgresException>(() => EjecutarAsync(sql))).SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task Sin_contexto_firmado_con_otra_instantanea_o_con_una_via_falsa_la_funcion_se_niega()
    {
        await using (var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena)))
        {
            await conexion.OpenAsync();
            await using var alta = new NpgsqlCommand(
                "SELECT * FROM public.app_inbound_tce_alta_trabajador(@a, gen_random_uuid(), 'X', 'X', '00000002W', NULL, 0, '{}', '{}', 'Normal', NULL)", conexion);
            alta.Parameters.AddWithValue("a", _a);
            var excepcion = await Assert.ThrowsAsync<PostgresException>(() => alta.ExecuteNonQueryAsync());
            excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            excepcion.MessageText.Should().Contain("Sin contexto firmado");
        }

        await using (var contexto = Contexto(_tce.Id, _gestorTce))
        {
            await using var transaccion = await contexto.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            (await Assert.ThrowsAsync<PostgresException>(() => new EscritorTrabajadoresContratistasEnBase(contexto)
                .DarDeAltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), TipoContratacion.CuentaAjena, [], Normal))).SqlState.Should().Be("25000");
        }

        async Task ViaInvalidaAsync(TipoViaAccesoAuditoria via, Guid tenantOrigen, Guid? viaId = null)
        {
            await using var contexto = Contexto(_tce.Id, _gestorTce, tenantOrigen);
            (await Assert.ThrowsAsync<PostgresException>(() => new EscritorTrabajadoresContratistasEnBase(contexto)
                .DarDeAltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), TipoContratacion.CuentaAjena, [], new(via, viaId)))).SqlState.Should().Be("22023");
        }

        await ViaInvalidaAsync(TipoViaAccesoAuditoria.SesionPrivilegiada, _tce.Id);
        await ViaInvalidaAsync(TipoViaAccesoAuditoria.Desconocida, _tce.Id);
        await ViaInvalidaAsync(TipoViaAccesoAuditoria.Normal, _otroTce.Id);
        await ViaInvalidaAsync(TipoViaAccesoAuditoria.Normal, _tce.Id, Guid.NewGuid());
        foreach (var delegada in new[] { TipoViaAccesoAuditoria.OperacionDelegada, TipoViaAccesoAuditoria.EncargoAdministracion })
        {
            await ViaInvalidaAsync(delegada, _otroTce.Id);
            await ViaInvalidaAsync(delegada, _tce.Id, Guid.NewGuid());
        }

        (await ContarAsync("""public."Trabajadores" WHERE "Dni" = @dni""", ("dni", DniLibre))).Should().Be(0);
    }

    // ---- El cambio y su registro, juntos ----

    [Theory]
    [InlineData("AltaPorCliente")]
    [InlineData("CorreccionPorCliente")]
    [InlineData("AsignacionConfirmada")]
    public async Task Si_falla_el_registro_de_cualquiera_de_los_dos_Tenants_no_hay_cambio(string accion)
    {
        var version = await VersionAsync(_ana);
        foreach (var tenant in new[] { _tec.Id, _tce.Id })
        {
            await EjecutarAsync($"""
                CREATE OR REPLACE FUNCTION public.registro_caido_de_prueba() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW."Accion" = '{accion}' AND NEW."TenantId" = '{tenant}' THEN
                        RAISE EXCEPTION 'Registro caído (simulado).';
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE OR REPLACE TRIGGER registro_caido_de_prueba BEFORE INSERT ON public."RegistrosAuditoria"
                    FOR EACH ROW EXECUTE FUNCTION public.registro_caido_de_prueba();
                """);

            var excepcion = await Assert.ThrowsAsync<PostgresException>(() => accion == "CorreccionPorCliente"
                ? CorregirAsync(_a, _ana, version, Ana("Gruista"), [])
                : AltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), [Destino(_a)]));

            excepcion.MessageText.Should().Contain("Registro caído");
            await NadaCambiaAsync();
        }
    }

    // ---- Concurrencia ----

    [Fact]
    public async Task Dos_altas_a_la_vez_con_el_mismo_DNI_crean_un_solo_Trabajador()
    {
        var respuestas = await Task.WhenAll(
            AltaAsync(_a, Guid.CreateVersion7(), Datos(DniLibre), []),
            AltaAsync(_b, Guid.CreateVersion7(), Datos(DniLibre), []));

        respuestas.Select(r => r.Respuesta).Should().BeEquivalentTo([RespuestaEscrituraTrabajador.Creado, RespuestaEscrituraTrabajador.DniExistente]);
        (await ContarAsync("""public."Trabajadores" WHERE "Dni" = @dni""", ("dni", DniLibre))).Should().Be(1);
    }

    [Fact]
    public async Task Dos_altas_a_la_vez_no_ocupan_las_dos_la_ultima_plaza()
    {
        await FijarCupoAsync(_b, 1);

        var respuestas = await Task.WhenAll(
            AltaAsync(_b, Guid.CreateVersion7(), Datos(DniLibre), [Destino(_b)]),
            AltaAsync(_b, Guid.CreateVersion7(), Datos("00000003A"), [Destino(_b)]));

        respuestas.Select(r => r.Respuesta).Should().BeEquivalentTo([RespuestaEscrituraTrabajador.Creado, RespuestaEscrituraTrabajador.SuperaCupo]);
        (await ContarAsync("""public."AsignacionesTrabajadorContratoAcceso" WHERE "ContratoAccesoId" = @b""", ("b", _b))).Should().Be(1);
    }

    [Fact]
    public async Task Dos_guardados_con_los_contratos_en_orden_inverso_no_se_interbloquean()
    {
        var version = await VersionAsync(_ana);

        var respuestas = await Task.WhenAll(
            CorregirAsync(_a, _ana, version, Ana(), [Destino(_b), Destino(_c)]),
            CorregirAsync(_a, _ana, version, Ana(), [Destino(_c), Destino(_b)]));

        respuestas.Select(r => r.Respuesta).Should().BeEquivalentTo([RespuestaEscrituraTrabajador.Corregido, RespuestaEscrituraTrabajador.SinCambios]);
        (await ContarAsync("""public."AsignacionesTrabajadorContratoAcceso" WHERE "TrabajadorId" = @ana""", ("ana", _ana))).Should().Be(3);
    }

    [Fact]
    public async Task Una_retirada_sin_confirmar_todavia_hace_esperar_al_guardado_que_despues_se_niega()
    {
        var version = await VersionAsync(_ana);
        await using var tec = Contexto(_tec.Id, _adminTec);
        await using var transaccion = await tec.Database.BeginTransactionAsync();
        (await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(x => x.Id == _anaEnA)).Retirar(_adminTec, DateTime.UtcNow);
        await tec.SaveChangesAsync();

        var guardado = CorregirAsync(_a, _ana, version, Ana("Gruista"), [Destino(_b)]);
        (await Task.WhenAny(guardado, Task.Delay(TimeSpan.FromSeconds(2)))).Should().NotBe(guardado, "espera a la retirada en curso");
        await transaccion.CommitAsync();

        (await guardado).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        await NadaCambiaAsync();
    }

    [Fact]
    public async Task La_Empresa_contratista_retira_en_el_acto_lo_que_asigno_el_Cliente_empresarial()
    {
        var id = Guid.CreateVersion7();
        var destino = Destino(_a);
        await AltaAsync(_a, id, Datos(DniLibre), [destino]);

        await RetirarAsync(destino.AsignacionId);

        (await LeerAsync(_a)).Should().NotContain(t => t.TrabajadorId == id);
        (await CorregirAsync(_a, id, await VersionAsync(id), Datos(DniLibre, "Otro"), [])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada);
        (await AltaAsync(_a, id, Datos(DniLibre), [destino])).Respuesta.Should().Be(RespuestaEscrituraTrabajador.NoEncontrada,
            "repetir el alta tampoco devuelve la relación");
    }

    // ---- Ayudas ----

    private static DatosTrabajadorContratista Datos(string dni, string? puesto = null) => new("Marta", "Soler", dni, puesto);

    private static DatosTrabajadorContratista Ana(string? puesto = null) => new("Ana", "Pérez", DniAna, puesto);

    private static DestinoTrabajadorContratista Destino(Guid contrato) => new(contrato, Guid.CreateVersion7());

    private async Task<EscrituraTrabajadorLeida> AltaAsync(Guid contrato, Guid id, DatosTrabajadorContratista datos,
        DestinoTrabajadorContratista[] destinos, Guid? tenant = null, Guid? usuario = null)
    {
        await using var contexto = Contexto(tenant ?? _tce.Id, usuario ?? _gestorTce);
        return await new EscritorTrabajadoresContratistasEnBase(contexto)
            .DarDeAltaAsync(contrato, id, datos, TipoContratacion.CuentaAjena, destinos, Normal);
    }

    private async Task<EscrituraTrabajadorLeida> CorregirAsync(Guid contrato, Guid id, Guid version, DatosTrabajadorContratista datos,
        DestinoTrabajadorContratista[] destinos, Guid? tenant = null, Guid? usuario = null)
    {
        await using var contexto = Contexto(tenant ?? _tce.Id, usuario ?? _gestorTce);
        return await new EscritorTrabajadoresContratistasEnBase(contexto).CorregirAsync(contrato, id, version, datos, destinos, Normal);
    }

    private async Task<IReadOnlyList<TrabajadorDelContratoLeido>> LeerAsync(Guid contrato, Guid? tenant = null, Guid? usuario = null)
    {
        await using var contexto = Contexto(tenant ?? _tce.Id, usuario ?? _gestorTce);
        return await new LectorTrabajadoresContratistasEnBase(contexto).TrabajadoresDelContratoAsync(contrato);
    }

    private async Task<string> DecidirAsync(Guid asignacion, bool confirmar)
    {
        await using var contexto = Contexto(_tce.Id, _gestorTce);
        return (await contexto.Database.SqlQuery<string>(
            $"""SELECT public.app_inbound_tce_decidir_asignacion({_a}, {asignacion}, {confirmar}, false) AS "Value" """).ToListAsync()).Single();
    }

    private async Task RetirarAsync(Guid asignacion)
    {
        await using var contexto = Contexto(_tec.Id, _adminTec);
        (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(x => x.Id == asignacion)).Retirar(_adminTec, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
    }

    /// <summary>
    /// Todos los Trabajadores, asignaciones, altas y registros de los cuatro Tenants siguen como en <paramref name="foto"/> (por
    /// defecto, la siembra), salvo los intentos esperados.
    /// </summary>
    private async Task NadaCambiaAsync(int noGuardados = 0, string? foto = null)
    {
        (await FotoAsync()).Should().Be(foto ?? _siembra);
        foreach (var tenant in new[] { _tce.Id, _tec.Id })
            (await RegistrosAsync(tenant, RegistroAuditoria.AccionTrabajadorNoGuardado)).Should().HaveCount(noGuardados);
    }

    // Sin la fecha de retirada: la pone la Empresa contratista en alguna de estas pruebas, y no es lo que se comprueba.
    private Task<string> FotoAsync() => EscalarAsync<string>($"""
        SELECT string_agg(f.linea, E'\n' ORDER BY f.linea) FROM (
            SELECT concat_ws(' ', 'trabajador', "Id", "Dni", "Nombre", "Apellidos", "Puesto", "Version") AS linea FROM public."Trabajadores"
            UNION ALL SELECT concat_ws(' ', 'asignacion', "Id", "ContratoAccesoId", "TrabajadorId", "Estado") FROM public."AsignacionesTrabajadorContratoAcceso"
            UNION ALL SELECT concat_ws(' ', 'alta', "Id") FROM public."AltasTrabajadorPorTce"
            UNION ALL SELECT concat_ws(' ', 'registro', "TenantId", "Accion", count(*)) FROM public."RegistrosAuditoria"
                       WHERE "Accion" <> '{RegistroAuditoria.AccionTrabajadorNoGuardado}' GROUP BY "TenantId", "Accion") f
        """);

    private Task<Guid> VersionAsync(Guid trabajador) =>
        EscalarAsync<Guid>("""SELECT "Version" FROM public."Trabajadores" WHERE "Id" = @id""", ("id", trabajador));

    private Task<string> EstadoAsync(Guid asignacion) =>
        EscalarAsync<string>("""SELECT "Estado"::text FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = @id""", ("id", asignacion));

    // Por SQL y no por el dominio: vale igual cuando el límite cambie de forma en el contrato.
    private async Task FijarCupoAsync(Guid contrato, int cupo) =>
        (await EjecutarAsync("""UPDATE public."ContratosAcceso" SET "CupoTrabajadores" = @cupo, "MotivoCupo" = 'Aforo del centro' WHERE "Id" = @id""",
            ("cupo", cupo), ("id", contrato))).Should().Be(1);

    private sealed record Registro(Guid Entidad, Guid? Usuario, string? Via, string Antes, string Despues);

    private async Task<List<Registro>> RegistrosAsync(Guid tenant, string accion)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """
            SELECT "EntidadId", COALESCE("UsuarioId", "ActorRealUsuarioId"), "ViaAcceso", COALESCE("DatosAntes"::text, ''), COALESCE("DatosDespues"::text, '')
              FROM public."RegistrosAuditoria" WHERE "TenantId" = @tenant AND "Accion" = @accion ORDER BY "FechaUtc"
            """, conexion);
        comando.Parameters.AddWithValue("tenant", tenant);
        comando.Parameters.AddWithValue("accion", accion);
        var registros = new List<Registro>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            registros.Add(new(lector.GetGuid(0), lector.IsDBNull(1) ? null : lector.GetGuid(1), lector.IsDBNull(2) ? null : lector.GetString(2),
                lector.GetString(3), lector.GetString(4)));
        return registros;
    }

    private Task<long> ContarAsync(string desde, params (string Nombre, object Valor)[] parametros) =>
        EscalarAsync<long>($"SELECT count(*) FROM {desde}", parametros);

    private async Task<T> EscalarAsync<T>(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            comando.Parameters.AddWithValue(nombre, valor);
        return (T)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<int> EjecutarAsync(string sql, params (string Nombre, object Valor)[] parametros)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        foreach (var (nombre, valor) in parametros)
            comando.Parameters.AddWithValue(nombre, valor);
        return await comando.ExecuteNonQueryAsync();
    }

    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorEscrituraTrabajadores", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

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
    // Con interceptor: el contexto de un comando completo, con los reintentos de producción.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, Guid? tenantOrigen = null, IInterceptor? interceptor = null)
    {
        ICurrentUserService? usuarioActual = usuario is { } id
            ? new CurrentUserServiceFalso(id, Roles.Administrador, tenantOrigenId: tenantOrigen ?? tenantId) : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n =>
            {
                n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL");
                if (interceptor is not null) n.EnableRetryOnFailure(3);
            });
        if (interceptor is not null)
            opciones.AddInterceptors(interceptor);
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
