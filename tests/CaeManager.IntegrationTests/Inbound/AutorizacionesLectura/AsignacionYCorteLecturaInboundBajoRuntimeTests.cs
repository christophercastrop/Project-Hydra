using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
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
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Asignación y corte de la lectura Inbound (B-09a2) bajo <c>cae_app_runtime</c> con contexto firmado por Tenant. TCE es el
/// Tenant del Cliente empresarial y dueño de los contratos de acceso; TEC, el Tenant de la Empresa contratista y Tenant
/// propietario de sus Documentos, del consentimiento, de las confirmaciones, de las revocaciones y de las asignaciones.
/// La lectura del Tenant TCE exige en SQL cuatro condiciones: consentimiento vigente de TEC (C1), ninguna revocación vigente
/// para el Tenant TCE (C2), contrato aceptado, es decir, gate D10 más confirmación vigente del par en Confirmado (C3), y,
/// para los Documentos de un Trabajador, su asignación vigente y Confirmada al contrato y a su Centro (C4). La siembra deja la lectura
/// abierta, que es el control de cada prueba, y cada prueba quita una sola pieza.
/// OTRO_TCE es un tercer Tenant con su propio contrato aceptado con TEC (y dos Empresas propias, para NombreTce nulo);
/// OTRO_TEC, un Tenant contratista con un contrato Activo de TCE, confirmación y asignación, pero sin consentimiento.
/// Reglas de dominio confirmadas por Chris, 2026-12-02: una revocación para el Tenant TCE sobrevive a una revocación global
/// y a un consentimiento nuevo, y NombreTce es la razón social de la Empresa propia única del Tenant TCE.
/// </summary>
public class AsignacionYCorteLecturaInboundBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Tenant _otroTec = new("Tenant de otra Empresa contratista");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTce = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly Guid _gestorTec = Guid.NewGuid();
    private readonly Guid _adminTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private const string Pagador = "cus_PagadorAsignacionYCorte";
    private const string NombreTce = "Cliente empresarial propia";

    private Guid _centro;
    private Guid _otroCentro;
    private Guid _contrato;
    private Guid _otroContrato;
    private Guid _pendiente;
    private Guid _otroPendiente;
    private Guid _rechazado;
    private Guid _conOtroTec;
    private Guid _pendienteOtroTec;
    private Guid _deOtroTce;
    private Guid _consentimiento;
    private Guid _confirmacion;
    private Guid _asignacionRosa;
    private Guid _luis;

    // Documentos de TEC.
    private Guid _deEmpresa;
    private Guid _deAna;
    private Guid _deLuis;
    private Guid _deEva;
    private Guid _deIker;
    private Guid _deRosa;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTce, _otroTec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroTce, _otroTce.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroTec, _otroTec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _gestorTec, _tec.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _adminTce, _tce.Id, roles[Roles.Administrador]);

            var propia = new Empresa(NombreTce, "B10380186");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
            var otroCentro = new Centro(propia.Id, propia.Id, "Otro Centro de trabajo");
            contexto.Centros.AddRange(centro, otroCentro);
            await contexto.SaveChangesAsync();

            Guid Contrato(Guid tenantContratista, bool pendiente = false)
            {
                var c = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null,
                    pendienteDeConfirmar: pendiente);
                c.VincularTenantContratista(tenantContratista);
                contexto.ContratosAcceso.Add(c);
                return c.Id;
            }

            _contrato = Contrato(_tec.Id);
            _otroContrato = Contrato(_tec.Id);
            _pendiente = Contrato(_tec.Id, pendiente: true);
            _otroPendiente = Contrato(_tec.Id, pendiente: true);
            _rechazado = Contrato(_tec.Id);
            _conOtroTec = Contrato(_otroTec.Id);
            _pendienteOtroTec = Contrato(_otroTec.Id, pendiente: true);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_centro, _otroCentro) = (centro.Id, otroCentro.Id);
            await PedidosDelCentroDePrueba.PedirAsync(contexto, _centro, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
            await PedidosDelCentroDePrueba.PedirAsync(contexto, _otroCentro, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        }

        await using (var contexto = Contexto(_otroTce.Id))
        {
            var una = new Empresa("Una Empresa propia de OTRO_TCE", "B10380210");
            var otra = new Empresa("Otra Empresa propia de OTRO_TCE", "B10380228");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(una, otra, contratistaLocal);
            var centro = new Centro(una.Id, una.Id, "Centro de OTRO_TCE");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(una.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            _deOtroTce = contrato.Id;
            await PedidosDelCentroDePrueba.PedirAsync(contexto, centro.Id, PedidosDelCentroDePrueba.Formacion, PedidosDelCentroDePrueba.Seguro);
        }

        Guid ana, luis, eva, iker, rosa, delOtroTec;
        await using (var contexto = Contexto(_tec.Id))
        {
            var propia = new Empresa("Empresa contratista", "B10380194");
            contexto.Empresas.Add(propia);
            var deTrabajador = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            var deEmpresa = new TipoDocumento("Seguro de responsabilidad civil", null, false, 2, AmbitoAplicacion.Empresa,
                sensibilidad: SensibilidadDocumental.SinDatosPersonales);
            contexto.TiposDocumento.AddRange(deTrabajador, deEmpresa);
            await contexto.SaveChangesAsync();

            var trabajadores = new[]
            {
                Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z"),
                Trabajador.DeEmpresa(propia.Id, "Luis", "García", "00000000T"),
                Trabajador.DeEmpresa(propia.Id, "Eva", "Ruiz", "00000001R"),
                Trabajador.DeEmpresa(propia.Id, "Iker", "Sanz", "00000002W"),
                Trabajador.DeEmpresa(propia.Id, "Rosa", "Gil", "00000003A"),
            };
            contexto.Trabajadores.AddRange(trabajadores);
            await contexto.SaveChangesAsync();
            (ana, luis, eva, iker, rosa) = (trabajadores[0].Id, trabajadores[1].Id, trabajadores[2].Id, trabajadores[3].Id, trabajadores[4].Id);

            var documentos = new[]
            {
                Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/empresa.pdf"),
                Documento.DeTrabajador(ana, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf"),
                Documento.DeTrabajador(luis, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/luis.pdf"),
                Documento.DeTrabajador(eva, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/eva.pdf"),
                Documento.DeTrabajador(iker, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/iker.pdf"),
                Documento.DeTrabajador(rosa, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/rosa.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_deEmpresa, _deAna, _deLuis, _deEva, _deIker, _deRosa) =
                (documentos[0].Id, documentos[1].Id, documentos[2].Id, documentos[3].Id, documentos[4].Id, documentos[5].Id);
        }

        await using (var contexto = Contexto(_otroTec.Id))
        {
            var propia = new Empresa("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(propia);
            await contexto.SaveChangesAsync();
            var trabajador = Trabajador.DeEmpresa(propia.Id, "Pau", "Vidal", "00000004G");
            contexto.Trabajadores.Add(trabajador);
            await contexto.SaveChangesAsync();
            delOtroTec = trabajador.Id;
        }

        // TEC, bajo el runtime: consiente, confirma a TCE y a OTRO_TCE, y asigna. Ana al contrato y su Centro; Eva a otro
        // contrato del mismo par; Iker al contrato con otro Centro; Rosa asignada y retirada; Luis sin asignar. Ana también
        // al contrato de OTRO_TCE, para que la lectura de OTRO_TCE tenga un Trabajador que perder.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var consentimiento = ConsentimientoLecturaDocumental.Otorgar(_usuarioTec, "v1", DateTime.UtcNow, await contexto.Empresas.Where(e => e.EsPropia && !e.EstaEliminado).Select(e => e.Id).SingleAsync());
            var confirmacion = ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioTec, DateTime.UtcNow);
            contexto.ConsentimientosLecturaDocumental.Add(consentimiento);
            contexto.ConfirmacionesTenantTce.AddRange(confirmacion, ConfirmacionTenantTce.Confirmar(_otroTce.Id, _usuarioTec, DateTime.UtcNow));
            AsignacionTrabajadorContratoAcceso Asignar(Guid tce, Guid contrato, Guid centro, Guid trabajador)
            {
                var a = AsignacionTrabajadorContratoAcceso.Asignar(tce, contrato, centro, trabajador, _usuarioTec, DateTime.UtcNow);
                contexto.AsignacionesTrabajadorContratoAcceso.Add(a);
                return a;
            }

            Asignar(_tce.Id, _contrato, _centro, ana);
            Asignar(_tce.Id, _otroContrato, _centro, eva);
            Asignar(_tce.Id, _contrato, _otroCentro, iker);
            var deRosa = Asignar(_tce.Id, _contrato, _centro, rosa);
            Asignar(_tce.Id, _rechazado, _centro, ana);
            Asignar(_tce.Id, _pendiente, _centro, ana);
            Asignar(_otroTce.Id, _deOtroTce, await CentroDelContratoAsync(_deOtroTce), ana);
            await contexto.SaveChangesAsync();
            // Nacen pendientes: TCE y OTRO_TCE las confirman antes de la retirada de Rosa, que congela su fila.
            await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id);
            deRosa.Retirar(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            (_consentimiento, _confirmacion, _asignacionRosa) = (consentimiento.Id, confirmacion.Id, deRosa.Id);
        }

        // OTRO_TEC confirma a TCE y asigna a su Trabajador, pero no consiente: su contrato con TCE no da lectura.
        await using (var contexto = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioOtroTec, DateTime.UtcNow));
            contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _conOtroTec, _centro, delOtroTec, _usuarioOtroTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _otroTec.Id);
        _luis = luis;

        await EjecutarComoPropietarioAsync("""UPDATE public."ContratosAcceso" SET "Estado" = 'Rechazado' WHERE "Id" = @id""", _rechazado);
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Con_las_cuatro_condiciones_lee_la_Empresa_y_el_Trabajador_asignado_y_la_traza_lleva_el_consentimiento()
    {
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.DocumentosAutorizadosAsync(_contrato)).Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deAna],
                "Luis no está asignado, Eva está en otro contrato del par, Iker en otro Centro y Rosa retirada");
            (await lector.ArchivoAutorizadoAsync(_contrato, _deAna)).Should().NotBeNull();
            (await lector.AutorizacionDelContratoAsync(_contrato)).Should().Be(
                new AutorizacionInboundDto(_contrato, _hoy.AddDays(-10), null, false, true, true, 1),
                "el Tenant TCE no recibe el id ni la fecha del consentimiento del Tenant TEC: el amparo que ve es su propio " +
                "contrato; el recuento cuenta solo las asignaciones vigentes del contrato y de su Centro");
        }

        var accesos = await AccesosAsync();
        accesos.Should().HaveCount(2, "un listado y una apertura; consultar la autorización no deja traza");
        accesos.Should().AllSatisfy(a =>
        {
            a.ConsentimientoId.Should().Be(_consentimiento);
            a.AutorizacionId.Should().BeNull();
            a.TenantLectorId.Should().Be(_tce.Id);
            a.ContratoAccesoId.Should().Be(_contrato);
        });
    }

    [Fact]
    public async Task Un_Trabajador_sin_asignar_de_otro_contrato_de_otro_Centro_o_retirado_no_sale_y_la_Empresa_si()
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);

        foreach (var (documento, motivo) in new[]
                 {
                     (_deLuis, "sin asignar"), (_deEva, "asignada a otro contrato del mismo par"),
                     (_deIker, "asignado con otro Centro"), (_deRosa, "asignación retirada"),
                 })
        {
            (await lector.DocumentosAutorizadosAsync(_contrato)).Select(d => d.DocumentoId).Should().NotContain(documento, motivo);
            (await lector.ArchivoAutorizadoAsync(_contrato, documento)).Should().BeNull(motivo);
        }

        (await lector.DocumentosAutorizadosAsync(_otroContrato)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo([_deEmpresa, _deEva], "control: Eva sí sale en el contrato al que está asignada");
    }

    [Fact]
    public async Task Un_contrato_que_cambia_de_Centro_deja_fuera_a_los_Trabajadores_asignados_al_Centro_anterior()
    {
        await EjecutarComoPropietarioAsync(
            """UPDATE public."ContratosAcceso" SET "CentroId" = @centro WHERE "Id" = @id""", _contrato, ("centro", _otroCentro));

        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var lector = new LectorDocumentosInboundEnBase(contexto);
        (await lector.DocumentosAutorizadosAsync(_contrato)).Select(d => d.DocumentoId).Should().BeEquivalentTo([_deEmpresa, _deIker],
            "Ana quedó asignada al Centro anterior; Iker, al nuevo");
    }

    [Fact]
    public async Task Sin_consentimiento_o_con_el_consentimiento_revocado_no_lee()
    {
        await NoLeeAsync(_tce.Id, _usuarioTce, _conOtroTec, "OTRO_TEC confirmó y asignó pero no consintió");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            (await contexto.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync(_tce.Id, _usuarioTce, _contrato, "consentimiento revocado");
    }

    [Fact]
    public async Task Un_Tenant_TCE_no_lee_un_contrato_que_no_es_suyo_aunque_el_Tenant_TEC_lo_haya_aceptado()
    {
        await NoLeeAsync(_tce.Id, _usuarioTce, _deOtroTce, "el contrato es de OTRO_TCE, no del Tenant TCE del contexto");
        await LeeAsync(_otroTce.Id, _usuarioOtroTce, _deOtroTce, [_deEmpresa, _deAna]);
    }

    [Fact]
    public async Task Revocado_el_Tenant_TCE_no_lee_restablecido_vuelve_a_leer_y_un_tercero_no_pierde_la_lectura()
    {
        RevocacionLecturaTenantTce revocacion;
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            revocacion = RevocacionLecturaTenantTce.Revocar(_tce.Id, _usuarioTec, DateTime.UtcNow);
            contexto.RevocacionesLecturaTenantTce.Add(revocacion);
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync(_tce.Id, _usuarioTce, _contrato, "revocación vigente para el Tenant TCE");
        await LeeAsync(_otroTce.Id, _usuarioOtroTce, _deOtroTce, [_deEmpresa, _deAna]);

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            (await contexto.RevocacionesLecturaTenantTce.SingleAsync(r => r.Id == revocacion.Id)).Restablecer(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa, _deAna]);
    }

    /// <summary>Regla confirmada por Chris, 2026-12-02: la revocación para un Tenant TCE sobrevive a un consentimiento nuevo.</summary>
    [Fact]
    public async Task Una_revocacion_del_Tenant_TCE_sobrevive_a_la_revocacion_global_y_a_un_consentimiento_nuevo()
    {
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
            (await contexto.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioTec, "v2", DateTime.UtcNow, await contexto.Empresas.Where(e => e.EsPropia && !e.EstaEliminado).Select(e => e.Id).SingleAsync()));
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync(_tce.Id, _usuarioTce, _contrato, "la revocación del Tenant TCE sigue vigente con el consentimiento nuevo");
        await LeeAsync(_otroTce.Id, _usuarioOtroTce, _deOtroTce, [_deEmpresa, _deAna]);
    }

    [Fact]
    public async Task Un_contrato_pendiente_o_rechazado_o_una_confirmacion_rechazada_no_dan_lectura()
    {
        await NoLeeAsync(_tce.Id, _usuarioTce, _pendiente, "contrato PendienteDeConfirmar, aunque Ana esté asignada");
        await NoLeeAsync(_tce.Id, _usuarioTce, _rechazado, "contrato Rechazado, aunque Ana esté asignada");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            var vigente = await contexto.ConfirmacionesTenantTce.SingleAsync(c => c.Id == _confirmacion);
            var rechazo = vigente.CambiarDecision(_usuarioTec, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
            contexto.ConfirmacionesTenantTce.Add(rechazo);
            await contexto.SaveChangesAsync();
        }

        await NoLeeAsync(_tce.Id, _usuarioTce, _contrato, "confirmación del par en Rechazado; la Confirmado quedó sustituida");
    }

    [Fact]
    public async Task Decidir_acepta_o_rechaza_solo_un_contrato_pendiente_vinculado_con_el_Tenant_TEC_del_contexto()
    {
        (await DecidirAsync(_otroTec.Id, _usuarioOtroTec, _pendiente, true)).Should().BeNull("el contrato no está vinculado con OTRO_TEC");
        // El Tenant TCE no decide su propio contrato, ni con su Administrador: la función pasa la guardia de rol (es
        // Administrador de su Tenant), pero solo toca contratos vinculados con el Tenant del contexto como Tenant TEC, así que
        // no cambia nada; que el contrato sigue Pendiente lo prueba la aceptación de abajo. Esto prueba la propiedad, no el rol.
        (await DecidirAsync(_tce.Id, _adminTce, _pendiente, true)).Should().BeNull("el Tenant TCE no acepta su propio contrato, ni con su Administrador");
        (await DecidirAsync(_tce.Id, _adminTce, _pendiente, false)).Should().BeNull("ni lo rechaza");
        // Solo un Administrador del Tenant TEC del contexto: ni el Gestor CAE del Tenant TCE sobre su propio contrato, ni una
        // cuenta del Tenant TEC sin ese rol, ni el Administrador del Tenant TEC con el contexto de otro Tenant.
        foreach (var (tenant, usuario, aceptar, motivo) in new (Guid, Guid, bool, string)[]
                 {
                     (_tce.Id, _usuarioTce, true, "el Gestor CAE del Tenant TCE no es Administrador"),
                     (_tec.Id, _gestorTec, true, "una cuenta del Tenant TEC que no es Administrador no acepta"),
                     (_tec.Id, _gestorTec, false, "ni rechaza, que además es irreversible"),
                     (_otroTec.Id, _usuarioTec, false, "el Administrador del Tenant TEC no lo es del Tenant del contexto"),
                 })
            (await FluentActions.Awaiting(() => DecidirAsync(tenant, usuario, _pendiente, aceptar)).Should().ThrowAsync<PostgresException>(motivo))
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, motivo);
        (await DecidirAsync(_tec.Id, _usuarioTec, _contrato, false)).Should().BeNull("un contrato Activo ya no está pendiente");
        (await DecidirAsync(_tec.Id, _usuarioTec, _pendiente, null)).Should().BeNull("sin decisión no hay cambio");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar", "ninguna de las llamadas anteriores lo cambió");
        (await EstadoAsync(_contrato)).Should().Be("Activo");

        (await DecidirAsync(_tec.Id, _usuarioTec, _pendiente, true)).Should().Be("Activo");
        (await DecidirAsync(_tec.Id, _usuarioTec, _otroPendiente, false)).Should().Be("Rechazado");
        (await DecidirAsync(_tec.Id, _usuarioTec, _pendiente, false)).Should().BeNull("una decisión tomada no se rehace");
        (await EstadoAsync(_pendiente)).Should().Be("Activo");
        (await EstadoAsync(_otroPendiente)).Should().Be("Rechazado");
        (await EstadoAsync(_pendienteOtroTec)).Should().Be("PendienteDeConfirmar");

        await LeeAsync(_tce.Id, _usuarioTce, _pendiente, [_deEmpresa, _deAna]);
    }

    [Fact]
    public async Task Ni_otra_Empresa_activa_ni_el_vinculo_del_contrato_suplen_la_Participacion_anulada_o_eliminada()
    {
        var futuro = await PendienteFuturoAsync();
        (await ContratosVinculadosAsync(_tec.Id, _usuarioTec)).Should().ContainSingle(c => c.ContratoAccesoId == futuro);
        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == futuro);
            contrato.AnularParticipacion(contrato.EmpresaContratistaId, _adminTce, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        // Solo la siembra puede marcar la baja lógica. El runtime carece de UPDATE sobre EstaEliminado.
        await EjecutarComoPropietarioAsync(
            """UPDATE public."ParticipacionesContratoAcceso" SET "EstaEliminado" = true WHERE "ContratoAccesoId" = @id""", _pendiente);
        await NoDecideNiEscribeAsync(futuro, "la Participación del Tenant TEC está anulada y la otra Empresa sigue activa");
        await NoDecideNiEscribeAsync(_pendiente, "la Participación está eliminada");
        await NoDecideNiEscribeAsync(_pendienteOtroTec, "la Participación pertenece a otro Tenant TEC");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task La_decision_solo_es_posible_antes_del_dia_de_la_retirada(int diasHastaRetirada)
    {
        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            // La aplicación solo registra retiradas hasta hoy. La base admite también una con efecto mañana.
            var fechaRetirada = DiaDeNegocio.Hoy().AddDays(diasHastaRetirada);
            (await contexto.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == _pendiente)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Estado, EstadoParticipacionContrato.Retirada)
                    .SetProperty(p => p.FechaRetirada, fechaRetirada)
                    .SetProperty(p => p.RetiradaPorUsuarioId, _adminTce)
                    .SetProperty(p => p.RetiradaEnUtc, DateTime.UtcNow))).Should().Be(1);
        }

        if (diasHastaRetirada == 0)
            await NoDecideNiEscribeAsync(_pendiente, "la retirada ya tiene efecto hoy en Madrid");
        else
            (await DecidirAsync(_tec.Id, _usuarioTec, _pendiente, false)).Should().Be("Rechazado");
    }

    [Fact]
    public async Task La_decision_de_una_Participacion_futura_bloquea_su_anulacion_hasta_el_commit()
    {
        var futuro = await PendienteFuturoAsync();
        await using var decision = Contexto(_tec.Id, _usuarioTec);
        await using var transaccion = await decision.Database.BeginTransactionAsync();
        (await DecidirAsync(decision, futuro, true)).Should().Be("Activo");
        await using var tce = Contexto(_tce.Id, _adminTce);
        var anulacion = AnularSoloParticipacionAsync(tce, futuro);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena,
            ((NpgsqlConnection)decision.Database.GetDbConnection()).ProcessID, anulacion,
            "la decisión retiene la Participación hasta confirmar la transacción");
        await transaccion.CommitAsync();
        (await anulacion).Should().Be(1);
        (await EstadoAsync(futuro)).Should().Be("Activo");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_decision_espera_a_la_anulacion_y_revalida_la_Participacion_antes_de_escribir(bool bloqueaContratoPrimero)
    {
        var futuro = await PendienteFuturoAsync();
        var antes = await FilaPendienteAsync(futuro);
        await using var tce = Contexto(_tce.Id, _adminTce);
        await using var transaccion = await tce.Database.BeginTransactionAsync();
        if (bloqueaContratoPrimero)
            await tce.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM public."ContratosAcceso" WHERE "Id" = {futuro} FOR NO KEY UPDATE""");
        else
            (await AnularSoloParticipacionAsync(tce, futuro)).Should().Be(1);
        var decision = DecidirAsync(_tec.Id, _usuarioTec, futuro, false);
        await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena,
            ((NpgsqlConnection)tce.Database.GetDbConnection()).ProcessID, decision,
            "el rechazo espera a la anulación en curso");
        // Si la decisión ya hubiera bloqueado la Participación antes del contrato, aquí habría un interbloqueo.
        if (bloqueaContratoPrimero)
            (await AnularSoloParticipacionAsync(tce, futuro)).Should().Be(1);
        await transaccion.CommitAsync();
        (await decision).Should().BeNull();
        (await FilaPendienteAsync(futuro)).Should().Be(antes);
    }

    private async Task<Guid> PendienteFuturoAsync()
    {
        await using var contexto = Contexto(_tce.Id, _adminTce);
        var anterior = await contexto.ContratosAcceso.SingleAsync(c => c.Id == _pendiente);
        var otra = Empresa.CrearComoContraparte("Otra Empresa contratista del contrato", "B10380202");
        contexto.Empresas.Add(otra);
        var inicio = _hoy.AddDays(10);
        var futuro = ContratoAcceso.Crear(anterior.ClienteEmpresarialId, _centro, anterior.EmpresaContratistaId,
            inicio, null, null, pendienteDeConfirmar: true);
        futuro.VincularTenantContratista(_tec.Id);
        futuro.AnadirParticipacion(otra.Id, inicio);
        contexto.ContratosAcceso.Add(futuro);
        await contexto.SaveChangesAsync();
        return futuro.Id;
    }

    // Aislamos la fila que protege FOR SHARE. Si se renovara también la Version del contrato, su propio
    // bloqueo podría hacer pasar las carreras incluso sin bloquear la Participación.
    private Task<int> AnularSoloParticipacionAsync(CaeManagerDbContext contexto, Guid contrato) =>
        contexto.ParticipacionesContratoAcceso.Where(p => p.ContratoAccesoId == contrato && p.TenantContratistaId == _tec.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Estado, EstadoParticipacionContrato.Anulada)
                .SetProperty(p => p.RetiradaPorUsuarioId, _adminTce)
                .SetProperty(p => p.RetiradaEnUtc, DateTime.UtcNow));

    private async Task NoDecideNiEscribeAsync(Guid contrato, string motivo)
    {
        var antes = await FilaPendienteAsync(contrato);
        foreach (var aceptar in new[] { true, false })
        {
            (await DecidirAsync(_tec.Id, _usuarioTec, contrato, aceptar)).Should().BeNull(motivo);
            (await FilaPendienteAsync(contrato)).Should().Be(antes, motivo);
        }
    }

    // xmin cambia incluso con un UPDATE que conserve Estado y Version.
    private async Task<string> FilaPendienteAsync(Guid contrato)
    {
        await using var contexto = Contexto(_tce.Id, _adminTce);
        return await contexto.Database.SqlQuery<string>($"""
            SELECT xmin::text AS "Value" FROM public."ContratosAcceso"
             WHERE "Id" = {contrato} AND "Estado" = 'PendienteDeConfirmar'
            """).SingleAsync();
    }

    /// <summary>
    /// El contrato es una fila del Tenant TCE, que la escribe bajo el runtime: sin el disparador devolvería a Activo lo que el
    /// Tenant TEC rechazó. Mutación declarada: quitar TR_ContratosAcceso_RechazoFinal deja esta prueba en rojo.
    /// </summary>
    [Fact]
    public async Task Un_contrato_Rechazado_no_cambia_de_estado_ni_bajo_el_runtime_del_Tenant_TCE_ni_con_la_identidad_propietaria()
    {
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            var reabrir = () => contexto.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE public."ContratosAcceso" SET "Estado" = 'Activo' WHERE "Id" = {_rechazado}""");
            (await reabrir.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);

            // Liberar el Id del Rechazado para dar de alta uno Activo con ese Id, que heredaría la asignación de Ana (C4).
            var liberarId = () => contexto.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE public."ContratosAcceso" SET "Id" = {Guid.NewGuid()} WHERE "Id" = {_rechazado}""");
            (await liberarId.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation,
                "el Id de un contrato no cambia: las asignaciones del Tenant TEC lo nombran");
        }

        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var comando = new NpgsqlCommand(
                $"""UPDATE public."ContratosAcceso" SET "Estado" = 'PendienteDeConfirmar' WHERE "Id" = '{_rechazado}'""", conexion);
            (await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation, "el rechazo es final para cualquier rol");
        }

        (await EstadoAsync(_rechazado)).Should().Be("Rechazado");
        (await DecidirAsync(_tec.Id, _usuarioTec, _rechazado, true)).Should().BeNull("tampoco el Tenant TEC lo rehace por la función");
        await NoLeeAsync(_tce.Id, _usuarioTce, _rechazado, "sigue Rechazado");
    }

    /// <summary>DN-7 en las funciones del Tenant TEC: sin la línea Inbound vigente del Tenant TCE, sus contratos ni se listan ni se deciden.</summary>
    [Fact]
    public async Task Sin_la_linea_Inbound_vigente_del_Tenant_TCE_sus_contratos_ni_se_listan_ni_se_deciden()
    {
        await EjecutarComoPropietarioAsync(
            """UPDATE public."ProductosContratados" SET "Estado" = 'Finalizado', "VigenteHastaUtc" = now() WHERE "TenantId" = @id""", _tce.Id);

        (await ContratosVinculadosAsync(_tec.Id, _usuarioTec)).Select(v => v.ContratoAccesoId)
            .Should().BeEquivalentTo([_deOtroTce], "OTRO_TCE conserva su línea Inbound");
        (await DecidirAsync(_tec.Id, _usuarioTec, _pendiente, true)).Should().BeNull("el Tenant TCE ya no tiene la línea Inbound vigente");
        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
    }

    [Fact]
    public async Task Contratos_vinculados_lista_solo_los_del_Tenant_TEC_del_contexto_con_el_nombre_de_la_Empresa_propia_unica()
    {
        var vinculados = await ContratosVinculadosAsync(_tec.Id, _usuarioTec);

        vinculados.Select(v => v.ContratoAccesoId).Should().BeEquivalentTo(
            [_contrato, _otroContrato, _pendiente, _otroPendiente, _rechazado, _deOtroTce]);
        vinculados.Where(v => v.TenantTceId == _tce.Id).Should().AllSatisfy(v => v.NombreTce.Should().Be(NombreTce));
        vinculados.Single(v => v.ContratoAccesoId == _deOtroTce).NombreTce
            .Should().BeNull("OTRO_TCE tiene dos Empresas propias: no hay una razón social que decir");
        vinculados.Single(v => v.ContratoAccesoId == _pendiente).Estado.Should().Be("PendienteDeConfirmar");
        vinculados.Single(v => v.ContratoAccesoId == _contrato).CentroNombre.Should().Be("Centro de trabajo");

        (await ContratosVinculadosAsync(_otroTec.Id, _usuarioOtroTec)).Select(v => v.ContratoAccesoId)
            .Should().BeEquivalentTo([_conOtroTec, _pendienteOtroTec]);
        (await ContratosVinculadosAsync(_tce.Id, _usuarioTce)).Should().BeEmpty("el Tenant TCE no es contratista de nadie");
    }

    /// <summary>
    /// B-06: el contacto de la Empresa contratista (ContactoNombre y ContactoCorreo del contrato de acceso) es un dato del
    /// Tenant TCE y no sale por ninguna función del Tenant TEC (revisión Codex 6.3 de la PR #528). Se mira el catálogo de la
    /// base migrada, no el texto de una migración: las columnas de salida de las dos funciones que proyectan contratos quedan
    /// fijadas tal cual, ninguna función <c>app_inbound_tec_*</c> tiene una columna de salida «Contacto…» y ninguna nombra
    /// esas dos columnas en su cuerpo. Lo que no observa: una función futura que serialice la fila entera del contrato
    /// (<c>to_jsonb(c)</c>, <c>row_to_json(c)</c>) en una columna propia; eso lo tiene que ver la revisión de esa función.
    /// <c>unnest</c> de dos arrays va sin esquema a propósito: solo así PostgreSQL lo trata como la forma de varios arrays
    /// (igual que en CredencialesTecBajoRuntimeTests).
    /// </summary>
    [Fact]
    public async Task Ninguna_funcion_del_Tenant_TEC_proyecta_ni_lee_el_contacto_de_la_Empresa_contratista()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        var funciones = new Dictionary<string, (List<string> Salida, string Cuerpo)>();
        await using (var comando = new NpgsqlCommand(
            """
            SELECT p.proname::text, p.prosrc,
                   COALESCE((SELECT pg_catalog.array_agg(a.nombre ORDER BY a.orden)
                               FROM unnest(p.proargnames, p.proargmodes::text[]) WITH ORDINALITY AS a(nombre, modo, orden)
                              WHERE a.modo IN ('t', 'o')), ARRAY[]::text[])
              FROM pg_catalog.pg_proc p
              JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace
             WHERE n.nspname = 'public' AND p.proname LIKE 'app\_inbound\_tec\_%'
            """, conexion))
        await using (var lector = await comando.ExecuteReaderAsync())
        {
            while (await lector.ReadAsync())
                funciones[lector.GetString(0)] = ([.. lector.GetFieldValue<string[]>(2)], lector.GetString(1));
        }

        funciones.Should().ContainKeys(["app_inbound_tec_contratos_vinculados", "app_inbound_tec_participacion_vigente"],
            "el instrumento ve las funciones del Tenant TEC de la base migrada");
        funciones["app_inbound_tec_contratos_vinculados"].Salida.Should().Equal(
            ["ContratoAccesoId", "TenantTceId", "NombreTce", "CentroId", "CentroNombre", "Estado", "FechaInicio", "FechaFin", "FechaCierreReal"],
            "la proyección permitida al Tenant TEC de un contrato de acceso es esta, sin el contacto de la Empresa contratista");
        funciones["app_inbound_tec_participacion_vigente"].Salida.Should().Equal(["ContratoAccesoId", "ParticipacionVigente"]);
        foreach (var (nombre, (salida, cuerpo)) in funciones)
        {
            salida.Should().NotContain(c => c.StartsWith("Contacto", StringComparison.Ordinal), nombre);
            cuerpo.Should().NotContainAny(["ContactoNombre", "ContactoCorreo"], nombre);
        }
    }

    [Fact]
    public async Task El_estado_de_centros_con_Tenant_TEC_firmado_sin_usuario_responde_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, _tec.Id);
        await using var control = new NpgsqlCommand(
            "SELECT public.app_ctx_tenant_id() = @tec AND public.app_ctx_usuario_id() IS NULL", conexion);
        control.Parameters.AddWithValue("tec", _tec.Id);
        (await control.ExecuteScalarAsync()).Should().Be(true);
        await using var comando = new NpgsqlCommand("SELECT * FROM public.app_inbound_tec_estado_centros()", conexion);
        (await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Las_funciones_del_Tenant_TEC_sin_contexto_firmado_responden_42501()
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        foreach (var sql in new[]
                 {
                     "SELECT * FROM public.app_inbound_tec_contratos_vinculados()",
                     "SELECT * FROM public.app_inbound_tec_estado_centros()",
                     "SELECT * FROM public.app_inbound_tec_participacion_vigente()",
                     $"SELECT * FROM public.app_inbound_tec_participacion_asignable('{_pendiente}')",
                     $"SELECT public.app_inbound_tec_decidir_contrato('{_pendiente}', true)",
                 })
        {
            await using var comando = new NpgsqlCommand(sql, conexion);
            (await FluentActions.Awaiting(() => comando.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }

        (await EstadoAsync(_pendiente)).Should().Be("PendienteDeConfirmar");
    }

    /// <summary>
    /// Hallazgo 11 de la auditoría: «Quién lee mis documentos» toma de <c>app_inbound_tec_participacion_vigente()</c> si cada
    /// contrato vinculado da lectura hoy, con el predicado de la lectura efectiva. Retirada la Participación vinculada, el
    /// contrato sigue Activo y la función de vigencia devuelve false. La lista del Tenant TEC deja de mostrarlo.
    /// <para>
    /// Se comparan las filas SQL completas que devuelve la función bajo <c>cae_app_runtime</c>, incluidas las propias con
    /// <c>false</c>, y no solo lo que deja pasar el lector, que descarta las <c>false</c>: así la prueba también cae si la
    /// función devuelve un contrato de otro Tenant TEC aunque sea con <c>false</c>. La llamada sin contexto firmado (42501) la
    /// fija <see cref="Las_funciones_del_Tenant_TEC_sin_contexto_firmado_responden_42501"/>.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Retirar_la_Participacion_del_Tenant_TEC_corta_la_lectura_y_oculta_el_contrato_aunque_participe_otra_Empresa()
    {
        var delTec = await FilasParticipacionVigenteAsync(_tec.Id, _usuarioTec);
        delTec.Should().BeEquivalentTo(
            [
                (_contrato, true), (_otroContrato, true), (_deOtroTce, true),
                (_pendiente, false), (_otroPendiente, false), (_rechazado, false),
            ],
            "control: una fila por contrato vinculado; dan lectura los aceptados y en vigor con la Participación del alta, " +
            "ni los Pendientes ni el Rechazado");
        delTec.Select(f => f.Contrato).Should().NotContain([_conOtroTec, _pendienteOtroTec],
            "ningún contrato de otro Tenant TEC sale, ni con false");

        var delOtroTec = await FilasParticipacionVigenteAsync(_otroTec.Id, _usuarioOtroTec);
        delOtroTec.Should().BeEquivalentTo([(_conOtroTec, true), (_pendienteOtroTec, false)],
            "cada Tenant TEC ve solo sus contratos; la Participación no depende de su consentimiento");
        delOtroTec.Select(f => f.Contrato).Should().NotContain(
            [_contrato, _otroContrato, _deOtroTce, _pendiente, _otroPendiente, _rechazado],
            "ningún contrato de otro Tenant TEC sale, ni con false");

        (await FilasParticipacionVigenteAsync(_tce.Id, _usuarioTce)).Should().BeEmpty("el Tenant TCE no es contratista de nadie");
        (await ConParticipacionVigenteAsync(_tec.Id, _usuarioTec)).Should().BeEquivalentTo(
            [_contrato, _otroContrato, _deOtroTce], "el lector deja solo las filas que dan lectura");
        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa, _deAna]);

        var otraEmpresa = Empresa.CrearComoContraparte("Otra Empresa contratista del contrato", "B10380202");
        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            contexto.Empresas.Add(otraEmpresa);
            await contexto.SaveChangesAsync();
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            contrato.AnadirParticipacion(otraEmpresa.Id, _hoy);
            await contexto.SaveChangesAsync();
        }

        (await FilasParticipacionVigenteAsync(_tec.Id, _usuarioTec)).Should().Contain((_contrato, true),
            "añadir otra Empresa contratista sin vínculo conserva la lectura del Tenant TEC");
        (await ContratosVinculadosAsync(_tec.Id, _usuarioTec)).Should().ContainSingle(v => v.ContratoAccesoId == _contrato);

        await using (var contexto = Contexto(_tce.Id, _adminTce))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato);
            var participacion = contrato.Participaciones.Should().ContainSingle(p => p.EmpresaContratistaId == otraEmpresa.Id).Which;
            participacion.TenantContratistaId.Should().BeNull("la otra Empresa contratista participa sin vincular su propio Tenant TEC");
            var ahora = DateTime.UtcNow;
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, DiaDeNegocio.De(ahora), _adminTce, ahora);
            await contexto.SaveChangesAsync();
            participacion.EstaActiva.Should().BeTrue();
        }

        (await FilasParticipacionVigenteAsync(_tec.Id, _usuarioTec)).Should().BeEquivalentTo(
            [
                (_contrato, false), (_otroContrato, true), (_deOtroTce, true),
                (_pendiente, false), (_otroPendiente, false), (_rechazado, false),
            ],
            "el día de la retirada la función de vigencia aún devuelve el identificador con false (D3)");
        (await ConParticipacionVigenteAsync(_tec.Id, _usuarioTec)).Should().BeEquivalentTo([_otroContrato, _deOtroTce],
            "el lector sigue a la función");
        await NoLeeAsync(_tce.Id, _usuarioTce, _contrato, "la Participación vinculada está retirada");
        (await EstadoAsync(_contrato)).Should().Be("Activo");
        (await ContratosVinculadosAsync(_tec.Id, _usuarioTec)).Select(v => v.ContratoAccesoId).Should().BeEquivalentTo(
            [_otroContrato, _deOtroTce, _pendiente, _otroPendiente, _rechazado],
            "la Participación de otra Empresa no permite al Tenant TEC seguir viendo el contrato");
    }

    private async Task<IReadOnlySet<Guid>> ConParticipacionVigenteAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await new LectorContratosVinculadosTecEnBase(contexto).ContratosConParticipacionVigenteAsync();
    }

    private sealed class FilaParticipacionVigente
    {
        public Guid ContratoAccesoId { get; set; }
        public bool ParticipacionVigente { get; set; }
    }

    // Las filas tal como salen de la función bajo cae_app_runtime con contexto firmado, sin pasar por el lector.
    private async Task<List<(Guid Contrato, bool Vigente)>> FilasParticipacionVigenteAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        var filas = await contexto.Database.SqlQueryRaw<FilaParticipacionVigente>(
            "SELECT * FROM public.app_inbound_tec_participacion_vigente()").ToListAsync();
        return filas.Select(f => (f.ContratoAccesoId, f.ParticipacionVigente)).ToList();
    }

    [Fact]
    public async Task Las_asignaciones_viven_en_el_Tenant_TEC_otro_Tenant_no_las_ve_ni_las_escribe()
    {
        (await ContarAsignacionesAsync(_tec.Id, _usuarioTec)).Should().Be(7, "control: el Tenant propietario ve las suyas");
        (await ContarAsignacionesAsync(_tce.Id, _usuarioTce)).Should().Be(0, "el Tenant TCE nombrado en la fila no la ve");
        (await ContarAsignacionesAsync(_otroTec.Id, _usuarioOtroTec)).Should().Be(1, "OTRO_TEC solo ve la suya");

        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        var insertar = () => contexto.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc")
            VALUES ({Guid.NewGuid()}, {_tec.Id}, {_tce.Id}, {_contrato}, {_centro}, {Guid.NewGuid()}, {_usuarioTce}, now())
            """);
        (await insertar.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege,
            "la política de RLS no deja escribir en el Tenant TEC desde el Tenant TCE");
    }

    [Fact]
    public async Task El_runtime_solo_actualiza_la_retirada_y_el_disparador_no_deja_nacer_retirada_ni_retirar_dos_veces()
    {
        await using (var conexion = new NpgsqlConnection(_cadena))
        {
            await conexion.OpenAsync();
            await using var privilegios = new NpgsqlCommand(
                """
                SELECT has_table_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'UPDATE'),
                       has_table_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'DELETE'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'RetiradaEnUtc', 'UPDATE'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'RetiradaPorUsuarioId', 'UPDATE'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'TrabajadorId', 'UPDATE'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'ContratoAccesoId', 'UPDATE'),
                       has_table_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'INSERT'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'Estado', 'UPDATE'),
                       has_column_privilege('cae_app_runtime', 'public."AsignacionesTrabajadorContratoAcceso"', 'DecididaEnUtc', 'UPDATE')
                """, conexion);
            await using var fila = await privilegios.ExecuteReaderAsync();
            (await fila.ReadAsync()).Should().BeTrue();
            Enumerable.Range(0, 9).Select(fila.GetBoolean).Should().Equal([false, false, true, true, false, false, true, false, false]);
        }

        var nace = await FallaComoTecAsync($"""
            INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc", "RetiradaPorUsuarioId", "RetiradaEnUtc")
            SELECT '{Guid.NewGuid()}', "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId", "TrabajadorId", "AsignadaPorUsuarioId",
                   now(), "AsignadaPorUsuarioId", now()
            FROM public."AsignacionesTrabajadorContratoAcceso" WHERE "Id" = '{_asignacionRosa}'
            """);
        nace.MessageText.Should().Contain("nace vigente");

        var segunda = await FallaComoTecAsync(
            $"""UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "RetiradaEnUtc" = now() WHERE "Id" = '{_asignacionRosa}'""");
        segunda.MessageText.Should().Contain("está retirada");
    }

    [Fact]
    public async Task El_Tenant_TEC_no_se_autoconfirma_ni_al_dar_de_alta_ni_despues()
    {
        var nace = await FallaComoTecAsync($"""
            INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc", "Estado", "DecididaEnUtc")
            VALUES ('{Guid.NewGuid()}', '{_tec.Id}', '{_tce.Id}', '{_contrato}', '{_centro}', '{_luis}', '{_usuarioTec}', now(), 'Confirmada', now())
            """);
        nace.MessageText.Should().Contain("nace pendiente de confirmar");

        var sinFecha = await FallaComoTecAsync($"""
            INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc", "Estado")
            VALUES ('{Guid.NewGuid()}', '{_tec.Id}', '{_tce.Id}', '{_contrato}', '{_centro}', '{_luis}', '{_usuarioTec}', now(), 'Confirmada')
            """);
        sinFecha.MessageText.Should().Contain("nace pendiente de confirmar", "el disparador corre antes que el CHECK de coherencia");

        // La ranura anterior no nombra las columnas nuevas: su alta toma el DEFAULT, se guarda y nace pendiente.
        var deLuis = Guid.NewGuid();
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                    "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc", "RetiradaPorUsuarioId", "RetiradaEnUtc")
                VALUES ({deLuis}, {_tec.Id}, {_tce.Id}, {_contrato}, {_centro}, {_luis}, {_usuarioTec}, now(), NULL, NULL)
                """)).Should().Be(1);

        var confirmar = await FallaComoTecAsync(
            $"""UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Confirmada', "DecididaEnUtc" = now() WHERE "Id" = '{deLuis}'""");
        confirmar.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "el runtime no tiene UPDATE sobre el estado");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == deLuis))
                .Should().Match<AsignacionTrabajadorContratoAcceso>(a =>
                    a.Estado == EstadoAsignacionTrabajadorContrato.PendienteDeConfirmar && a.DecididaEnUtc == null);

        // Pendiente, Luis no da lectura (C4) ni cuenta en la autorización; confirmado por el Tenant TCE, sí.
        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa, _deAna]);
        (await AutorizacionAsync()).Should().Be(1);
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(1);
        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa, _deAna, _deLuis]);
        (await AutorizacionAsync()).Should().Be(2);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var volver = new NpgsqlCommand(
            $"""UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'PendienteDeConfirmar', "DecididaEnUtc" = NULL WHERE "Id" = '{deLuis}'""",
            conexion);
        (await FluentActions.Awaiting(() => volver.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.MessageText.Should().Contain("no vuelve a pendiente");
    }

    [Fact]
    public async Task Una_asignacion_Rechazada_no_pasa_a_Confirmada_ni_con_la_identidad_propietaria()
    {
        // La ranura anterior da de alta a Luis sin nombrar el estado: nace pendiente.
        var deLuis = Guid.NewGuid();
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            (await contexto.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO public."AsignacionesTrabajadorContratoAcceso" ("Id", "TenantId", "TenantTceId", "ContratoAccesoId", "CentroId",
                    "TrabajadorId", "AsignadaPorUsuarioId", "AsignadaEnUtc")
                VALUES ({deLuis}, {_tec.Id}, {_tce.Id}, {_contrato}, {_centro}, {_luis}, {_usuarioTec}, now())
                """)).Should().Be(1);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        async Task<int> DecidirComoPropietarioAsync(Guid asignacion, string estado)
        {
            await using var comando = new NpgsqlCommand(
                """UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = @estado, "DecididaEnUtc" = now() WHERE "Id" = @id""",
                conexion);
            comando.Parameters.AddWithValue("estado", estado);
            comando.Parameters.AddWithValue("id", asignacion);
            return await comando.ExecuteNonQueryAsync();
        }

        (await DecidirComoPropietarioAsync(deLuis, "Rechazada")).Should().Be(1, "control positivo: el propietario decide una pendiente");
        var reabrir = await FluentActions.Awaiting(() => DecidirComoPropietarioAsync(deLuis, "Confirmada"))
            .Should().ThrowAsync<PostgresException>();
        reabrir.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        reabrir.Which.MessageText.Should().Contain("está rechazada");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            (await contexto.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.Id == deLuis)).Estado
                .Should().Be(EstadoAsignacionTrabajadorContrato.Rechazada);
        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa, _deAna]);

        // Confirmada → Rechazada está permitida: el Tenant TCE puede rechazar después de confirmar (PR 2,
        // app_inbound_tce_decidir_asignacion; DecisionAsignacionesTceBajoRuntimeTests lo prueba por la función).
        Guid deAna;
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
            deAna = await contexto.AsignacionesTrabajadorContratoAcceso
                .Where(a => a.ContratoAccesoId == _contrato && a.CentroId == _centro && a.RetiradaEnUtc == null
                            && a.Estado == EstadoAsignacionTrabajadorContrato.Confirmada)
                .Select(a => a.Id).SingleAsync();
        (await DecidirComoPropietarioAsync(deAna, "Rechazada")).Should().Be(1);
        await LeeAsync(_tce.Id, _usuarioTce, _contrato, [_deEmpresa]);
    }

    private async Task<int> AutorizacionAsync()
    {
        await using var contexto = Contexto(_tce.Id, _usuarioTce);
        return (await new LectorDocumentosInboundEnBase(contexto).AutorizacionDelContratoAsync(_contrato))!.Trabajadores;
    }

    private async Task NoLeeAsync(Guid tenant, Guid usuario, Guid contrato, string motivo)
    {
        var antes = (await AccesosAsync()).Count;
        await using (var contexto = Contexto(tenant, usuario))
        {
            var lector = new LectorDocumentosInboundEnBase(contexto);
            (await lector.DocumentosAutorizadosAsync(contrato)).Should().BeEmpty(motivo);
            (await lector.ArchivoAutorizadoAsync(contrato, _deEmpresa)).Should().BeNull(motivo);
            (await lector.ArchivoAutorizadoAsync(contrato, _deAna)).Should().BeNull(motivo);
            (await lector.AutorizacionDelContratoAsync(contrato)).Should().BeNull(motivo);
        }

        (await AccesosAsync()).Should().HaveCount(antes, $"una lectura que no se dio no deja traza ({motivo})");
    }

    private async Task LeeAsync(Guid tenant, Guid usuario, Guid contrato, Guid[] esperados)
    {
        await using var contexto = Contexto(tenant, usuario);
        (await new LectorDocumentosInboundEnBase(contexto).DocumentosAutorizadosAsync(contrato)).Select(d => d.DocumentoId)
            .Should().BeEquivalentTo(esperados);
    }

    private async Task<List<AccesoLecturaInboundFila>> AccesosAsync()
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        return await contexto.AccesosLecturaInbound
            .Select(a => new AccesoLecturaInboundFila(a.ConsentimientoId, a.AutorizacionId, a.TenantLectorId, a.ContratoAccesoId))
            .ToListAsync();
    }

    private sealed record AccesoLecturaInboundFila(Guid? ConsentimientoId, Guid? AutorizacionId, Guid TenantLectorId, Guid ContratoAccesoId);

    private async Task<string?> DecidirAsync(Guid tenant, Guid usuario, Guid contrato, bool? aceptar)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await DecidirAsync(contexto, contrato, aceptar);
    }

    private static async Task<string?> DecidirAsync(CaeManagerDbContext contexto, Guid contrato, bool? aceptar)
    {
        return (await contexto.Database.SqlQueryRaw<string?>(
            """SELECT public.app_inbound_tec_decidir_contrato(@contrato, @aceptar) AS "Value" """,
            new NpgsqlParameter("contrato", contrato),
            new NpgsqlParameter("aceptar", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)aceptar ?? DBNull.Value }).ToListAsync()).Single();
    }

    private sealed class ContratoVinculado
    {
        public Guid ContratoAccesoId { get; set; }
        public Guid TenantTceId { get; set; }
        public string? NombreTce { get; set; }
        public Guid CentroId { get; set; }
        public string? CentroNombre { get; set; }
        public string Estado { get; set; } = "";
        public DateOnly FechaInicio { get; set; }
        public DateOnly? FechaFin { get; set; }
    }

    private async Task<List<ContratoVinculado>> ContratosVinculadosAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        return await contexto.Database.SqlQueryRaw<ContratoVinculado>(
            "SELECT * FROM public.app_inbound_tec_contratos_vinculados()").ToListAsync();
    }

    private async Task<string> EstadoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "Estado" FROM public."ContratosAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", contrato);
        return (string)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<Guid> CentroDelContratoAsync(Guid contrato)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand("""SELECT "CentroId" FROM public."ContratosAcceso" WHERE "Id" = @id""", conexion);
        comando.Parameters.AddWithValue("id", contrato);
        return (Guid)(await comando.ExecuteScalarAsync())!;
    }

    private async Task EjecutarComoPropietarioAsync(string sql, Guid id, (string Nombre, Guid Valor)? otro = null)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(sql, conexion);
        comando.Parameters.AddWithValue("id", id);
        if (otro is { } p)
            comando.Parameters.AddWithValue(p.Nombre, p.Valor);
        (await comando.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private async Task<long> ContarAsignacionesAsync(Guid tenant, Guid usuario)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.OpenConnectionAsync();
        await using var comando = new NpgsqlCommand("""SELECT count(*) FROM public."AsignacionesTrabajadorContratoAcceso" """,
            (NpgsqlConnection)contexto.Database.GetDbConnection());
        return (long)(await comando.ExecuteScalarAsync())!;
    }

    private async Task<PostgresException> FallaComoTecAsync(string sql)
    {
        await using var contexto = Contexto(_tec.Id, _usuarioTec);
        return (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(sql))
            .Should().ThrowAsync<PostgresException>()).Which;
    }

    private static ProductoContratado LineaInboundVigente() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        Pagador, TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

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
