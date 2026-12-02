using CaeManager.Application.Common;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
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

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// Señales sin datos X-3 e índice de documentos por validar (B-21a) bajo <c>cae_app_runtime</c> con contexto firmado.
/// TCE y OTRO_TCE son Tenants del Cliente empresarial, dueños de los contratos de acceso, de las señales y del índice; TEC y
/// OTRO_TEC, Tenants de la Empresa contratista y Tenants propietarios de sus Documentos. La siembra deja abierta la lectura
/// de TEC para TCE (contrato Activo) y para OTRO_TCE (su contrato), con Ana asignada a los dos contratos y Luis sin asignar;
/// TCE tiene además un contrato Pendiente con TEC (Ana asignada, sin C3) y uno con OTRO_TEC, que confirmó y asignó a Pau
/// pero no consintió (sin C1). Cada mutación que mata una prueba va en su comentario.
/// </summary>
public class SenalesEIndicePendientesBajoRuntimeTests : IAsyncLifetime
{
    private const string DocumentoSubido = "DocumentoSubido";
    private const string Pagador = "cus_PagadorSenalesInbound";

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant del Cliente empresarial");
    private readonly Tenant _tec = new("Tenant de la Empresa contratista");
    private readonly Tenant _otroTce = new("Tenant de otro Cliente empresarial");
    private readonly Tenant _otroTec = new("Tenant de otra Empresa contratista");
    private readonly Guid _usuarioTce = Guid.NewGuid();
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTce = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    private Guid _contrato;
    private Guid _pendiente;
    private Guid _conOtroTec;
    private Guid _deOtroTce;
    private Guid _tipoTce;

    private Guid _deEmpresa;
    private Guid _deAna;
    private Guid _deLuis;
    private Guid _dePau;

    public async Task InitializeAsync()
    {
        Guid centroTce;
        await using (var contexto = Contexto(_tce.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tce, _tec, _otroTce, _otroTec);
            var roles = await contexto.Roles.ToDictionaryAsync(r => r.Name!, r => r.Id);
            Cuenta(contexto, _usuarioTce, _tce.Id, roles[Roles.GestorCae]);
            Cuenta(contexto, _usuarioTec, _tec.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroTce, _otroTce.Id, roles[Roles.Administrador]);
            Cuenta(contexto, _usuarioOtroTec, _otroTec.Id, roles[Roles.Administrador]);

            var propia = new Empresa("Cliente empresarial propia", "B10380186");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de trabajo");
            contexto.Centros.Add(centro);
            var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(tipo);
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
            _pendiente = Contrato(_tec.Id, pendiente: true);
            _conOtroTec = Contrato(_otroTec.Id);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (centroTce, _tipoTce) = (centro.Id, tipo.Id);
        }

        Guid centroOtroTce;
        await using (var contexto = Contexto(_otroTce.Id))
        {
            var propia = new Empresa("Empresa propia de OTRO_TCE", "B10380210");
            var contratistaLocal = Empresa.CrearComoContraparte("Empresa contratista", "B10380194");
            contexto.Empresas.AddRange(propia, contratistaLocal);
            var centro = new Centro(propia.Id, propia.Id, "Centro de OTRO_TCE");
            contexto.Centros.Add(centro);
            await contexto.SaveChangesAsync();
            var contrato = ContratoAcceso.Crear(propia.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            contexto.ProductosContratados.Add(LineaInboundVigente());
            await contexto.SaveChangesAsync();
            (_deOtroTce, centroOtroTce) = (contrato.Id, centro.Id);
        }

        Guid ana;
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
            var anaT = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            var luisT = Trabajador.DeEmpresa(propia.Id, "Luis", "García", "00000000T");
            contexto.Trabajadores.AddRange(anaT, luisT);
            await contexto.SaveChangesAsync();
            var documentos = new[]
            {
                Documento.DeEmpresa(propia.Id, deEmpresa.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/empresa.pdf"),
                Documento.DeTrabajador(anaT.Id, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/ana.pdf"),
                Documento.DeTrabajador(luisT.Id, deTrabajador.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "tec/luis.pdf"),
            };
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (ana, _deEmpresa, _deAna, _deLuis) = (anaT.Id, documentos[0].Id, documentos[1].Id, documentos[2].Id);
        }

        Guid pau;
        await using (var contexto = Contexto(_otroTec.Id))
        {
            var propia = new Empresa("Otra Empresa contratista", "B10380236");
            contexto.Empresas.Add(propia);
            var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var pauT = Trabajador.DeEmpresa(propia.Id, "Pau", "Vidal", "00000004G");
            contexto.Trabajadores.Add(pauT);
            await contexto.SaveChangesAsync();
            var documento = Documento.DeTrabajador(pauT.Id, tipo.Id, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, "otro/pau.pdf");
            contexto.Documentos.Add(documento);
            await contexto.SaveChangesAsync();
            (pau, _dePau) = (pauT.Id, documento.Id);
        }

        // TEC, bajo el runtime: consiente, confirma a TCE y a OTRO_TCE y asigna a Ana a los tres contratos; Luis, sin asignar.
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioTec, "v1", DateTime.UtcNow));
            contexto.ConfirmacionesTenantTce.AddRange(
                ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioTec, DateTime.UtcNow),
                ConfirmacionTenantTce.Confirmar(_otroTce.Id, _usuarioTec, DateTime.UtcNow));
            contexto.AsignacionesTrabajadorContratoAcceso.AddRange(
                AsignacionTrabajadorContratoAcceso.Asignar(_tce.Id, _contrato, centroTce, ana, _usuarioTec, DateTime.UtcNow),
                AsignacionTrabajadorContratoAcceso.Asignar(_tce.Id, _pendiente, centroTce, ana, _usuarioTec, DateTime.UtcNow),
                AsignacionTrabajadorContratoAcceso.Asignar(_otroTce.Id, _deOtroTce, centroOtroTce, ana, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        // OTRO_TEC confirma a TCE y asigna a Pau, pero no consiente.
        await using (var contexto = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            contexto.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioOtroTec, DateTime.UtcNow));
            contexto.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, _conOtroTec, centroTce, pau, _usuarioOtroTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Una_subida_de_la_Empresa_avisa_a_cada_Tenant_TCE_que_la_lee_por_su_contrato_aceptado_y_a_nadie_mas()
    {
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);

        // Mata: quitar app_inbound_lectura_del_contrato (avisaría también por el contrato Pendiente, sin C3) o filtrar por un
        // Tenant TCE recibido de fuera (OTRO_TCE no recibiría la suya).
        (await SenalesAsync()).Should().BeEquivalentTo(new[]
        {
            new Senal(_tce.Id, _tec.Id, _contrato, DocumentoSubido, _deEmpresa, false),
            new Senal(_otroTce.Id, _tec.Id, _deOtroTce, DocumentoSubido, _deEmpresa, false),
        });
    }

    [Fact]
    public async Task Un_Documento_de_Trabajador_solo_avisa_por_los_contratos_a_los_que_esta_asignado()
    {
        await SenalarAsync(_tec.Id, _usuarioTec, _deAna);
        await SenalarAsync(_tec.Id, _usuarioTec, _deLuis);

        // Mata: quitar app_inbound_documentos_del_contrato (Luis, sin asignar, avisaría; C4).
        (await SenalesAsync()).Select(s => (s.TenantId, s.ContratoAccesoId, s.ObjetoId)).Should().BeEquivalentTo(new[]
        {
            (_tce.Id, _contrato, _deAna),
            (_otroTce.Id, _deOtroTce, _deAna),
        });
    }

    [Fact]
    public async Task Sin_consentimiento_o_con_el_Tenant_TCE_revocado_no_avisa()
    {
        // Mata: quitar C1 (OTRO_TEC confirmó y asignó a Pau, pero no consintió).
        await SenalarAsync(_otroTec.Id, _usuarioOtroTec, _dePau);
        (await SenalesAsync()).Should().BeEmpty("OTRO_TEC no consintió");

        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            contexto.RevocacionesLecturaTenantTce.Add(RevocacionLecturaTenantTce.Revocar(_tce.Id, _usuarioTec, DateTime.UtcNow));
            await contexto.SaveChangesAsync();
        }

        // Mata: quitar C2 (la revocación para TCE no corta su aviso; OTRO_TCE, sin revocar, sí lo recibe).
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);
        (await SenalesAsync()).Select(s => s.TenantId).Should().Equal(_otroTce.Id);
    }

    [Fact]
    public async Task Ni_un_Tenant_TEC_avisa_con_un_Documento_ajeno_ni_un_Tenant_TCE_se_avisa_a_si_mismo()
    {
        // Mata: tomar el Tenant TEC del Documento en vez del contexto firmado.
        await SenalarAsync(_tec.Id, _usuarioTec, _dePau);
        // Mata: quitar «TenantContratistaId = v_tec» (TCE se fabricaría una señal con un Documento de TEC).
        await SenalarAsync(_tce.Id, _usuarioTce, _deEmpresa);

        (await SenalesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Senalar_es_idempotente_mientras_no_se_procesa_y_vuelve_a_avisar_despues()
    {
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);

        // Mata: quitar ON CONFLICT DO NOTHING (la segunda llamada fallaría por el índice único) o el índice único filtrado.
        (await SenalesAsync()).Where(s => s.TenantId == _tce.Id).Should().ContainSingle();

        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            // Un minuto de margen: CreadaEnUtc es el now() del servidor, y su reloj no es el de la prueba.
            (await contexto.SenalesInbound.SingleAsync()).MarcarProcesada(DateTime.UtcNow.AddMinutes(1));
            await contexto.SaveChangesAsync();
        }

        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);
        // Mata: un índice único sin el filtro de ProcesadaEnUtc (una subida posterior ya no avisaría).
        (await SenalesAsync()).Where(s => s.TenantId == _tce.Id).Select(s => s.Procesada).Should().BeEquivalentTo([true, false]);
    }

    [Fact]
    public async Task Un_tipo_desconocido_un_id_nulo_o_la_falta_de_contexto_firmado_fallan()
    {
        // Mata: quitar la guarda del tipo o del id (22023), o la del contexto firmado (42501).
        await using (var contexto = Contexto(_tec.Id, _usuarioTec))
        {
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                "SELECT public.app_inbound_senalar('Texto libre', @id)", new NpgsqlParameter("id", _deEmpresa)))
                .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22023");
            (await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlRawAsync(
                "SELECT public.app_inbound_senalar('DocumentoSubido', NULL::uuid)"))
                .Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("22023");
        }

        await using var sinContexto = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await sinContexto.OpenAsync();
        await using var orden = new NpgsqlCommand("SELECT public.app_inbound_senalar('DocumentoSubido', @id)", sinContexto);
        orden.Parameters.AddWithValue("id", _deEmpresa);
        (await FluentActions.Awaiting(() => orden.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should().Be("42501");
        (await SenalesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Cada_Tenant_TCE_ve_solo_sus_senales_y_el_Tenant_TEC_que_avisa_no_ve_ninguna()
    {
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);

        // Mata: una política que no aísle por Tenant o que deje leer al Tenant de origen.
        (await ContarAsync(_tce.Id, _usuarioTce, "SenalesInbound")).Should().Be(1);
        (await ContarAsync(_otroTce.Id, _usuarioOtroTce, "SenalesInbound")).Should().Be(1);
        (await ContarAsync(_tec.Id, _usuarioTec, "SenalesInbound")).Should().Be(0);
        (await ContarAsync(_otroTec.Id, _usuarioOtroTec, "SenalesInbound")).Should().Be(0);
    }

    [Fact]
    public async Task El_runtime_del_Tenant_TCE_no_inserta_no_borra_ni_reescribe_una_senal_y_solo_la_procesa_una_vez()
    {
        await SenalarAsync(_tec.Id, _usuarioTec, _deEmpresa);

        // Mata: GRANT INSERT, GRANT DELETE o un UPDATE más amplio que ProcesadaEnUtc.
        (await FallaComoAsync(_tce.Id, _usuarioTce,
            $"""INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_tec.Id}', '{_contrato}', 'DocumentoSubido', '{_deLuis}', now())"""))
            .SqlState.Should().Be("42501");
        (await FallaComoAsync(_tce.Id, _usuarioTce, """DELETE FROM public."SenalesInbound" """)).SqlState.Should().Be("42501");
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."SenalesInbound" SET "ObjetoId" = '{_deLuis}'"""))
            .SqlState.Should().Be("42501");

        await EjecutarComoAsync(_tce.Id, _usuarioTce, """UPDATE public."SenalesInbound" SET "ProcesadaEnUtc" = now()""");
        // Mata: quitar el disparador TR_SenalesInbound_SoloSeProcesa (la segunda marca pisaría la primera).
        (await FallaComoAsync(_tce.Id, _usuarioTce, """UPDATE public."SenalesInbound" SET "ProcesadaEnUtc" = now() + interval '1 minute'"""))
            .SqlState.Should().Be("23514");
    }

    [Fact]
    public async Task La_senal_solo_admite_su_tipo_y_nace_sin_procesar_aunque_la_escriba_el_propietario()
    {
        // Mata: quitar CK_SenalesInbound_Tipo (texto libre en la señal) o la rama INSERT del disparador.
        (await FallaComoPropietarioAsync(
            $"""INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_tec.Id}', '{_contrato}', 'Ana Pérez subió su PRL', '{_deAna}', now())"""))
            .SqlState.Should().Be("23514");
        (await FallaComoPropietarioAsync(
            $"""INSERT INTO public."SenalesInbound" ("Id", "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "CreadaEnUtc", "ProcesadaEnUtc") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_tec.Id}', '{_contrato}', 'DocumentoSubido', '{_deAna}', now(), now())"""))
            .SqlState.Should().Be("23514");
    }

    [Fact]
    public async Task El_indice_lo_escribe_el_Tenant_TCE_y_ningun_otro_Tenant_lo_ve()
    {
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            contexto.PendientesValidacionInbound.Add(Indexar(_deAna, trabajador: Guid.NewGuid(), tipo: _tipoTce));
            await contexto.SaveChangesAsync();
        }

        // Mata: una política que no aísle por Tenant (OTRO_TCE, TEC u OTRO_TEC verían la entrada).
        (await ContarAsync(_tce.Id, _usuarioTce, "PendientesValidacionInbound")).Should().Be(1);
        (await ContarAsync(_otroTce.Id, _usuarioOtroTce, "PendientesValidacionInbound")).Should().Be(0);
        (await ContarAsync(_tec.Id, _usuarioTec, "PendientesValidacionInbound")).Should().Be(0);
        (await ContarAsync(_otroTec.Id, _usuarioOtroTec, "PendientesValidacionInbound")).Should().Be(0);

        // Mata: un WITH CHECK que deje escribir en otro Tenant.
        (await FallaComoAsync(_otroTce.Id, _usuarioOtroTce,
            $"""INSERT INTO public."PendientesValidacionInbound" ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "FechaEmision", "IndexadoEnUtc", "Estado") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_contrato}', '{_tec.Id}', '{_deEmpresa}', current_date, now(), 'PendienteDeVeredicto')"""))
            .SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task Una_entrada_sale_una_vez_del_indice_no_se_borra_y_su_procedencia_no_cambia()
    {
        PendienteValidacionInbound entrada;
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            entrada = Indexar(_deEmpresa);
            contexto.PendientesValidacionInbound.Add(entrada);
            await contexto.SaveChangesAsync();
        }

        // Mata: GRANT DELETE o un UPDATE más amplio que Estado y ResueltoEnUtc.
        (await FallaComoAsync(_tce.Id, _usuarioTce, """DELETE FROM public."PendientesValidacionInbound" """)).SqlState.Should().Be("42501");
        (await FallaComoAsync(_tce.Id, _usuarioTce, $"""UPDATE public."PendientesValidacionInbound" SET "DocumentoOrigenId" = '{_deLuis}'"""))
            .SqlState.Should().Be("42501");

        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).ResolverConVeredicto(DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        // Mata: quitar la rama «ya resuelta» del disparador (un veredicto se podría deshacer).
        (await FallaComoAsync(_tce.Id, _usuarioTce,
            """UPDATE public."PendientesValidacionInbound" SET "Estado" = 'PendienteDeVeredicto', "ResueltoEnUtc" = NULL"""))
            .SqlState.Should().Be("23514");
        (await FallaComoAsync(_tce.Id, _usuarioTce, """UPDATE public."PendientesValidacionInbound" SET "Estado" = 'Retirado'"""))
            .SqlState.Should().Be("23514");
    }

    [Fact]
    public async Task Solo_hay_una_entrada_pendiente_por_contrato_y_Documento_y_una_resuelta_deja_volver_a_indexar()
    {
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            contexto.PendientesValidacionInbound.Add(Indexar(_deEmpresa));
            await contexto.SaveChangesAsync();
        }

        // Mata: quitar el índice único filtrado IX_PendientesValidacionInbound_UnaPendiente.
        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            contexto.PendientesValidacionInbound.Add(Indexar(_deEmpresa));
            (await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>())
                .WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");
        }

        await using (var contexto = Contexto(_tce.Id, _usuarioTce))
        {
            (await contexto.PendientesValidacionInbound.SingleAsync()).Retirar(DateTime.UtcNow);
            contexto.PendientesValidacionInbound.Add(Indexar(_deEmpresa));
            await contexto.SaveChangesAsync();
        }

        // Mata: un índice único sin el filtro de Estado (lo resuelto bloquearía volver a indexar).
        (await ContarAsync(_tce.Id, _usuarioTce, "PendientesValidacionInbound")).Should().Be(2);
    }

    [Fact]
    public async Task Una_entrada_nace_pendiente_y_con_el_Tenant_TEC_distinto_del_propio()
    {
        // Mata: quitar la rama INSERT del disparador o CK_PendientesValidacionInbound_OrigenEnOtroTenant.
        (await FallaComoAsync(_tce.Id, _usuarioTce,
            $"""INSERT INTO public."PendientesValidacionInbound" ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "FechaEmision", "IndexadoEnUtc", "Estado", "ResueltoEnUtc") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_contrato}', '{_tec.Id}', '{_deEmpresa}', current_date, now(), 'Retirado', now())"""))
            .SqlState.Should().Be("23514");
        (await FallaComoAsync(_tce.Id, _usuarioTce,
            $"""INSERT INTO public."PendientesValidacionInbound" ("Id", "TenantId", "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "FechaEmision", "IndexadoEnUtc", "Estado") VALUES ('{Guid.NewGuid()}', '{_tce.Id}', '{_contrato}', '{_tce.Id}', '{_deEmpresa}', current_date, now(), 'PendienteDeVeredicto')"""))
            .SqlState.Should().Be("23514");
    }

    [Fact]
    public async Task Los_privilegios_de_las_dos_tablas_son_los_declarados()
    {
        // Mata: cualquier GRANT de más o de menos sobre las dos tablas.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        async Task<bool> TieneAsync(string rol, string tabla, string privilegio)
        {
            await using var orden = new NpgsqlCommand($"SELECT has_table_privilege('{rol}', 'public.\"{tabla}\"', '{privilegio}')", conexion);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }
        async Task<bool> TieneColumnaAsync(string rol, string tabla, string columna)
        {
            await using var orden = new NpgsqlCommand(
                $"SELECT has_column_privilege('{rol}', 'public.\"{tabla}\"', '{columna}', 'UPDATE')", conexion);
            return (bool)(await orden.ExecuteScalarAsync())!;
        }

        foreach (var tabla in new[] { "SenalesInbound", "PendientesValidacionInbound" })
        {
            (await TieneAsync("cae_app_runtime", tabla, "SELECT")).Should().BeTrue(tabla);
            (await TieneAsync("cae_app_runtime", tabla, "DELETE")).Should().BeFalse(tabla);
            (await TieneAsync("cae_app_runtime", tabla, "UPDATE")).Should().BeFalse($"{tabla}: solo UPDATE por columna");
            (await TieneAsync("cae_app_soporte", tabla, "SELECT")).Should().BeTrue(tabla);
            foreach (var p in new[] { "INSERT", "UPDATE", "DELETE" })
                (await TieneAsync("cae_app_soporte", tabla, p)).Should().BeFalse($"{tabla} {p}");
            foreach (var p in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
                (await TieneAsync("cae_app_aprovisionamiento", tabla, p)).Should().BeFalse($"{tabla} {p}");
        }

        (await TieneAsync("cae_app_runtime", "SenalesInbound", "INSERT")).Should().BeFalse("solo app_inbound_senalar inserta señales");
        (await TieneAsync("cae_app_runtime", "PendientesValidacionInbound", "INSERT")).Should().BeTrue();
        (await TieneColumnaAsync("cae_app_runtime", "SenalesInbound", "ProcesadaEnUtc")).Should().BeTrue();
        (await TieneColumnaAsync("cae_app_runtime", "SenalesInbound", "ObjetoId")).Should().BeFalse();
        (await TieneColumnaAsync("cae_app_runtime", "PendientesValidacionInbound", "Estado")).Should().BeTrue();
        (await TieneColumnaAsync("cae_app_runtime", "PendientesValidacionInbound", "ResueltoEnUtc")).Should().BeTrue();
        foreach (var columna in new[] { "ContratoAccesoId", "TenantOrigenId", "DocumentoOrigenId", "TrabajadorOrigenId", "TipoDocumentoId" })
            (await TieneColumnaAsync("cae_app_runtime", "PendientesValidacionInbound", columna)).Should().BeFalse(columna);
    }

    private PendienteValidacionInbound Indexar(Guid documento, Guid? trabajador = null, Guid? tipo = null) =>
        PendienteValidacionInbound.Indexar(new PendienteValidacionInbound.Procedencia(_contrato, _tec.Id, documento),
            trabajador, tipo, _hoy.AddMonths(-1), null, DateTime.UtcNow);

    private sealed record Senal(Guid TenantId, Guid TenantOrigenId, Guid ContratoAccesoId, string Tipo, Guid ObjetoId, bool Procesada);

    private async Task SenalarAsync(Guid tenant, Guid usuario, Guid objeto)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.ExecuteSqlRawAsync(
            "SELECT public.app_inbound_senalar('DocumentoSubido', @id)", new NpgsqlParameter("id", objeto));
    }

    // Como propietario, que evita la RLS: lo que hay de verdad en la tabla, de todos los Tenants.
    private async Task<List<Senal>> SenalesAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            """SELECT "TenantId", "TenantOrigenId", "ContratoAccesoId", "Tipo", "ObjetoId", "ProcesadaEnUtc" IS NOT NULL FROM public."SenalesInbound" """,
            conexion);
        var senales = new List<Senal>();
        await using var filas = await orden.ExecuteReaderAsync();
        while (await filas.ReadAsync())
            senales.Add(new Senal(filas.GetGuid(0), filas.GetGuid(1), filas.GetGuid(2), filas.GetString(3), filas.GetGuid(4), filas.GetBoolean(5)));
        return senales;
    }

    private async Task<long> ContarAsync(Guid tenant, Guid usuario, string tabla)
    {
        await using var contexto = Contexto(tenant, usuario);
        await contexto.Database.OpenConnectionAsync();
        await using var orden = new NpgsqlCommand($"""SELECT count(*) FROM public."{tabla}" """,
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
