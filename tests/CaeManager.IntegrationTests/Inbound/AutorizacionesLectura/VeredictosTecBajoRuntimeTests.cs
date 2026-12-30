using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <c>app_inbound_tec_veredictos_v2()</c> bajo <c>cae_app_runtime</c> con el contexto firmado, tal como la deja
/// <c>VeredictosTecPorNivel</c>: el Tenant TEC lee el veredicto que el Tenant TCE dio sobre sus propios Documentos
/// (evidencias con <c>"TenantOrigenId"</c> = el Tenant TEC del contexto), solo por contratos de acceso que pasan el gate D10
/// con una participación vigente de ese Tenant TEC y, si la evidencia es de un Trabajador, solo si ese Trabajador está vivo y
/// tiene una asignación vigente y Confirmada al contrato y a su Centro. Sin ninguna identidad de Gestor CAE (P-4) y sin la
/// causa ni el motivo de una evidencia de salud. Todos los contratos comparten Centro, Cliente empresarial y tipo, así que lo
/// único que separa un veredicto que se lee de uno que no es el contrato, su Tenant TCE, el origen o la asignación.
/// </summary>
public partial class VeredictosTecBajoRuntimeTests : IAsyncLifetime
{
    private const string FuncionAnterior = "public.app_inbound_tec_veredictos()";
    private const string Funcion = "public.app_inbound_tec_veredictos_v2()";
    private const string ConEnlaces = "public.app_inbound_tec_veredictos_v3()";
    private const string HuellaFicticia = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static readonly DateTime Validada = new(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Rechazada = new(2026, 11, 11, 12, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime Revalidada = new(2026, 11, 12, 8, 45, 0, DateTimeKind.Utc);

    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Logística Delta Sur S.A.");
    private readonly Tenant _tceSinLinea = new("Tenant TCE sin línea Inbound");
    private readonly Tenant _tec = new("Montajes Moncayo S.L.");
    private readonly Tenant _otroTec = new("Otro Tenant TEC de prueba");
    private readonly Guid _usuarioTec = Guid.NewGuid();
    private readonly Guid _usuarioOtroTec = Guid.NewGuid();
    private readonly Guid _gestorTce = Guid.NewGuid();
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();
    private DateOnly EmisionEvidencia => _hoy.AddDays(-20);
    private DateOnly VencimientoEvidencia => _hoy.AddDays(300);

    private Guid _activo;
    private Guid _formacion;
    private Guid _docAceptado;
    private Guid _docRechazado;
    private Guid _docIncompleto;
    private Guid _docRevalidado;
    private Guid _docEmpresa;
    private readonly Dictionary<string, Guid> _deSalud = [];
    private readonly Dictionary<string, Guid> _excluidos = [];

    private int Legibles => 5 + _deSalud.Count;

    public async Task InitializeAsync()
    {
        await using (var migrador = Contexto(_tce.Id))
        {
            await migrador.Database.MigrateAsync();
            migrador.Tenants.AddRange(_tce, _tceSinLinea, _tec, _otroTec);
            await migrador.SaveChangesAsync();
        }

        // Trabajadores del Tenant TEC: uno por cada caso de asignación.
        var (asignado, pendiente, retirado, eliminado, deOtroContrato, sinAsignacion, anonimizado, rechazado) = await TrabajadoresTecAsync();

        ContratoAcceso activo;
        ContratoAcceso otroActivo;
        await using (var contexto = Contexto(_tce.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial de Delta Sur", "B10380186", false, null, null);
            var contratistaLocal = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Nave logística de Delta Sur");
            contexto.Centros.Add(centro);
            var formacion = new TipoDocumento("Formación específica del puesto", null, false, 0, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            var aptitud = new TipoDocumento("Certificado de aptitud médica", 12, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
            aptitud.EstablecerSoloConclusionAptitud(true);
            var saludSinMarca = new TipoDocumento("Informe de vigilancia de la salud", null, false, 2, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.CategoriaEspecialSalud);
            contexto.TiposDocumento.AddRange(formacion, aptitud, saludSinMarca);
            await contexto.SaveChangesAsync();
            _formacion = formacion.Id;

            ContratoAcceso Contrato(bool vincular = true, bool pendienteDeConfirmar = false, DateOnly? inicio = null, DateOnly? fin = null)
            {
                var c = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, inicio ?? _hoy.AddDays(-10), fin, null,
                    pendienteDeConfirmar: pendienteDeConfirmar);
                if (vincular) c.VincularTenantContratista(_tec.Id);
                contexto.ContratosAcceso.Add(c);
                return c;
            }

            activo = Contrato();
            otroActivo = Contrato();
            var excluidos = new Dictionary<string, ContratoAcceso>
            {
                ["pendiente de confirmar"] = Contrato(pendienteDeConfirmar: true),
                ["sin vincular"] = Contrato(vincular: false),
                // Dos días de margen: el día de negocio de la función sale de now() y el del fixture de DiaDeNegocio.Hoy().
                ["fin ya pasado"] = Contrato(inicio: _hoy.AddDays(-30), fin: _hoy.AddDays(-2)),
                ["inicio futuro"] = Contrato(inicio: _hoy.AddDays(2)),
            };
            var suspendido = Contrato();
            suspendido.Suspender();
            excluidos["suspendido"] = suspendido;
            var finalizado = Contrato();
            finalizado.Finalizar(_hoy.AddDays(-1));
            excluidos["finalizado"] = finalizado;
            var eliminadoContrato = Contrato();
            eliminadoContrato.MarcarComoEliminado(Guid.NewGuid());
            excluidos["contrato eliminado"] = eliminadoContrato;
            contexto.ProductosContratados.Add(LineaInbound());
            await contexto.SaveChangesAsync();
            _activo = activo.Id;

            // Los veredictos que se leen sin restricción de salud: cuatro del Trabajador asignado y uno de la Empresa.
            var aceptada = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado);
            var rechazada = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado);
            rechazada.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "El escaneo no se lee en la segunda página.", _gestorTce, Rechazada);
            var revalidada = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado);
            revalidada.Rechazar(CausaRechazoEvidenciaInbound.FaltaFirmaOSello, "Falta el sello de la entidad formadora.", _gestorTce, Rechazada);
            revalidada.Validar(_gestorTce, Revalidada);
            var deEmpresa = Evidencia(activo.Id, _tec.Id, formacion.Id, trabajador: null);
            var incompleta = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado);
            incompleta.Rechazar(CausaRechazoEvidenciaInbound.Otro, "Falta la segunda página.", _gestorTce, Rechazada);
            contexto.EvidenciasInbound.AddRange(aceptada, rechazada, revalidada, deEmpresa, incompleta);
            // Siembra la causa mediante EF para aislar la lectura del Tenant TEC del flujo de materialización.
            contexto.Entry(incompleta).Property(e => e.CausaRechazo).CurrentValue = CausaRechazoEvidenciaInbound.Incompleto;
            _docIncompleto = incompleta.DocumentoOrigenId;
            _docAceptado = aceptada.DocumentoOrigenId;
            _docRechazado = rechazada.DocumentoOrigenId;
            _docRevalidado = revalidada.DocumentoOrigenId;
            _docEmpresa = deEmpresa.DocumentoOrigenId;

            // Las de salud, rechazadas con un motivo que no debe salir. Si llevan una conclusión de aptitud no sale ni la fila, sea
            // cual sea: por el tipo del Tenant TCE marcado o por haber llegado así aunque el tipo elegido no sea de salud.
            var deSalud = new Dictionary<string, EvidenciaInbound>
            {
                ["tipo de solo conclusión"] = Evidencia(activo.Id, _tec.Id, aptitud.Id, asignado, soloConclusion: true),
                ["tipo de solo conclusión con Apto"] = Evidencia(activo.Id, _tec.Id, aptitud.Id, asignado, soloConclusion: true,
                    conclusion: ConclusionAptitud.Apto),
                ["tipo de salud sin la marca"] = Evidencia(activo.Id, _tec.Id, saludSinMarca.Id, asignado),
                ["llegó como solo conclusión"] = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado, soloConclusion: true),
            };
            foreach (var (caso, evidencia) in deSalud)
            {
                evidencia.Rechazar(CausaRechazoEvidenciaInbound.Otro, "Motivo clínico ficticio que no debe salir.", _gestorTce, Rechazada);
                contexto.EvidenciasInbound.Add(evidencia);
                contexto.Entry(evidencia).Property(e => e.CausaRechazo).CurrentValue = CausaRechazoEvidenciaInbound.Incompleto;
                (evidencia.SoloConclusionAptitud ? _excluidos : _deSalud)[caso] = evidencia.DocumentoOrigenId;
            }

            // Lo que no se lee por la evidencia o por la asignación: en el contrato que sí pasa el gate.
            var baja = Evidencia(activo.Id, _tec.Id, formacion.Id, asignado);
            baja.MarcarComoEliminado(Guid.NewGuid());
            var porTrabajador = new Dictionary<string, EvidenciaInbound>
            {
                ["evidencia eliminada"] = baja,
                ["evidencia de otro Tenant TEC"] = Evidencia(activo.Id, _otroTec.Id, formacion.Id, trabajador: null),
                ["asignación pendiente de confirmar"] = Evidencia(activo.Id, _tec.Id, formacion.Id, pendiente),
                ["asignación Confirmada y retirada"] = Evidencia(activo.Id, _tec.Id, formacion.Id, retirado),
                ["Trabajador eliminado con asignación Confirmada"] = Evidencia(activo.Id, _tec.Id, formacion.Id, eliminado),
                ["asignación Confirmada solo a otro contrato"] = Evidencia(activo.Id, _tec.Id, formacion.Id, deOtroContrato),
                ["Trabajador sin asignación"] = Evidencia(activo.Id, _tec.Id, formacion.Id, sinAsignacion),
                ["Trabajador anonimizado con asignación Confirmada"] = Evidencia(activo.Id, _tec.Id, formacion.Id, anonimizado),
                ["asignación Rechazada por el Tenant TCE"] = Evidencia(activo.Id, _tec.Id, formacion.Id, rechazado),
                // Aptitud de solo conclusión Aceptada, con «Apto» o «No apto»: no sale (la función nunca revela la conclusión).
                ["aptitud Aceptada con No apto"] = Evidencia(activo.Id, _tec.Id, aptitud.Id, asignado, soloConclusion: true),
                ["aptitud Aceptada con Apto"] = Evidencia(activo.Id, _tec.Id, aptitud.Id, asignado, soloConclusion: true,
                    conclusion: ConclusionAptitud.Apto),
                // Un id que no es un Trabajador del Tenant TEC: la asignación no existe.
                ["Trabajador inventado"] = Evidencia(activo.Id, _tec.Id, formacion.Id, Guid.NewGuid()),
            };
            foreach (var (caso, evidencia) in porTrabajador)
            {
                contexto.EvidenciasInbound.Add(evidencia);
                _excluidos[caso] = evidencia.DocumentoOrigenId;
            }

            // Y en cada contrato que no pasa el gate D10, una de la Empresa (sin asignación que la excluya por otro motivo).
            foreach (var (caso, contrato) in excluidos)
            {
                var evidencia = Evidencia(contrato.Id, _tec.Id, formacion.Id, trabajador: null);
                contexto.EvidenciasInbound.Add(evidencia);
                _excluidos[caso] = evidencia.DocumentoOrigenId;
            }

            await contexto.SaveChangesAsync();
        }

        // Asignaciones en el Tenant TEC: se confirman todas las que hay y después nace la que queda pendiente.
        await using (var tec = Contexto(_tec.Id))
        {
            void Asignar(ContratoAcceso contrato, Guid trabajador) =>
                tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _tce.Id, contrato.Id, contrato.CentroId, trabajador, _usuarioTec, DateTime.UtcNow.AddMinutes(-5)));

            Asignar(activo, asignado);
            Asignar(activo, retirado);
            Asignar(activo, eliminado);
            Asignar(activo, anonimizado);
            Asignar(otroActivo, deOtroContrato);
            await tec.SaveChangesAsync();
        }
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _tec.Id)).Should().Be(5);
        await using (var tec = Contexto(_tec.Id))
        {
            foreach (var trabajador in new[] { pendiente, rechazado })
                tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    _tce.Id, activo.Id, activo.CentroId, trabajador, _usuarioTec, DateTime.UtcNow.AddMinutes(-1)));
            var aRetirar = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync(a => a.TrabajadorId == retirado);
            aRetirar.Retirar(_usuarioTec, DateTime.UtcNow);
            var trabajadorEliminado = await tec.Trabajadores.SingleAsync(t => t.Id == eliminado);
            trabajadorEliminado.MarcarComoEliminado(_usuarioTec);
            var trabajadorAnonimizado = await tec.Trabajadores.SingleAsync(t => t.Id == anonimizado);
            trabajadorAnonimizado.Anonimizar(DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }

        // El Tenant TCE rechaza una asignación: con el rol de migraciones, como ConfirmacionAsignacionesDePrueba confirma.
        await using (var propietario = new NpgsqlConnection(_cadena))
        {
            await propietario.OpenAsync();
            await using var rechazar = new NpgsqlCommand(
                """
                UPDATE public."AsignacionesTrabajadorContratoAcceso" SET "Estado" = 'Rechazada', "DecididaEnUtc" = now()
                 WHERE "TenantId" = @tenant AND "TrabajadorId" = @trabajador AND "Estado" = 'PendienteDeConfirmar'
                """, propietario);
            rechazar.Parameters.AddWithValue("tenant", _tec.Id);
            rechazar.Parameters.AddWithValue("trabajador", rechazado);
            (await rechazar.ExecuteNonQueryAsync()).Should().Be(1);
        }

        // Un Tenant TCE con contrato Activo vinculado al mismo Tenant TEC y una evidencia de la Empresa, pero sin la línea Inbound.
        await using (var contexto = Contexto(_tceSinLinea.Id))
        {
            var cliente = Empresa.CrearComoCliente("Cliente empresarial sin línea", "B10380210", false, null, null);
            var contratistaLocal = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(cliente, contratistaLocal);
            var centro = new Centro(cliente.Id, cliente.Id, "Centro sin línea Inbound");
            contexto.Centros.Add(centro);
            var tipo = new TipoDocumento("Formación del puesto sin línea", null, false, 0, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(tipo);
            var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratistaLocal.Id, _hoy.AddDays(-10), null, null);
            contrato.VincularTenantContratista(_tec.Id);
            contexto.ContratosAcceso.Add(contrato);
            await contexto.SaveChangesAsync();
            var evidencia = Evidencia(contrato.Id, _tec.Id, tipo.Id, trabajador: null);
            contexto.EvidenciasInbound.Add(evidencia);
            await contexto.SaveChangesAsync();
            _excluidos["Tenant TCE sin línea"] = evidencia.DocumentoOrigenId;
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task El_Tenant_TEC_lee_el_veredicto_de_sus_Trabajadores_con_asignacion_Confirmada_y_de_su_Empresa()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        filas.Should().HaveCount(Legibles);
        filas.Should().OnlyContain(f => f.ContratoAccesoId == _activo);
        filas.Single(f => f.DocumentoOrigenId == _docAceptado).Should().Be(
            new Fila(_activo, _docAceptado, _formacion, "Aceptada", null, null, Validada, EmisionEvidencia, VencimientoEvidencia));
        filas.Single(f => f.DocumentoOrigenId == _docRechazado).Should().Be(
            new Fila(_activo, _docRechazado, _formacion, "Rechazada", "Ilegible", "El escaneo no se lee en la segunda página.",
                Rechazada, EmisionEvidencia, VencimientoEvidencia));
        filas.Single(f => f.DocumentoOrigenId == _docIncompleto).Should().Be(
            new Fila(_activo, _docIncompleto, _formacion, "Rechazada", "Incompleto", "Falta la segunda página.",
                Rechazada, EmisionEvidencia, VencimientoEvidencia));
        // Vuelta a validar: el último rechazo sigue en la evidencia como hecho pasado, pero ya no es el veredicto.
        filas.Single(f => f.DocumentoOrigenId == _docRevalidado).Should().Be(
            new Fila(_activo, _docRevalidado, _formacion, "Aceptada", null, null, Revalidada, EmisionEvidencia, VencimientoEvidencia));
        filas.Single(f => f.DocumentoOrigenId == _docEmpresa).Should().Be(
            new Fila(_activo, _docEmpresa, _formacion, "Aceptada", null, null, Validada, EmisionEvidencia, VencimientoEvidencia),
            "un documento de la Empresa no pide asignación");
    }

    [Fact]
    public async Task Una_evidencia_de_salud_rechazada_oculta_causa_motivo_emision_y_vencimiento()
    {
        var filas = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);

        foreach (var (caso, documento) in _deSalud)
        {
            var fila = filas.Single(f => f.DocumentoOrigenId == documento);
            (fila.Estado, fila.CausaRechazo, fila.MotivoRechazo, fila.FechaVeredictoUtc).Should().Be(("Rechazada", null, null, Rechazada), caso);
            fila.FechaEmision.Should().BeNull(caso);
            fila.FechaVencimiento.Should().BeNull(caso);
        }

        // Control: la base sí guarda la causa y el motivo de esas evidencias; lo que los calla es la función.
        foreach (var (caso, documento) in _deSalud)
            (await CausaYMotivoGuardadosAsync(documento)).Should().Be(("Incompleto", "Motivo clínico ficticio que no debe salir."), caso);
    }

    [Fact]
    public async Task Los_rechazos_de_Apto_y_No_apto_se_ocultan_por_igual_antes_y_despues_del_corte()
    {
        var antes = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        foreach (var caso in new[] { "tipo de solo conclusión", "tipo de solo conclusión con Apto" })
        {
            antes.Should().NotContain(f => f.DocumentoOrigenId == _excluidos[caso], caso);
            (await EvidenciaExisteAsync(_excluidos[caso])).Should().BeTrue($"control: la evidencia «{caso}» existe y la quita la función");
        }

        await using (var contexto = Contexto(_tce.Id))
        {
            var contrato = await contexto.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _activo);
            var segunda = Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
            contexto.Empresas.Add(segunda);
            contrato.AnadirParticipacion(segunda.Id, _hoy.AddDays(-6));
            await contexto.SaveChangesAsync();
            var corte = DateTime.UtcNow;
            contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-1), _gestorTce, corte.AddDays(-1));
            await contexto.SaveChangesAsync();
            contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy, TratamientoRequisitosReingreso.Limpiar, _gestorTce, corte);
            await contexto.SaveChangesAsync();
        }

        var despues = await LeerComoRuntimeAsync(_tec.Id, _usuarioTec);
        despues.Should().BeEmpty("ver solo algunos rechazos revelaría la conclusión de salud");
    }

    [Fact]
    public async Task Sin_asignacion_Confirmada_vigente_sin_Trabajador_vivo_o_sin_gate_D10_no_da_filas()
    {
        var documentos = (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Select(f => f.DocumentoOrigenId).ToList();

        documentos.Should().Contain(_docAceptado, "control: con el mismo tipo, el Trabajador con asignación Confirmada sí se lee");
        foreach (var (caso, documento) in _excluidos)
        {
            documentos.Should().NotContain(documento, caso);
            (await EvidenciaExisteAsync(documento)).Should().BeTrue($"control: la evidencia «{caso}» existe y la quita la función");
        }
    }

    [Fact]
    public async Task Otro_Tenant_TEC_no_ve_nada_aunque_la_GUC_diga_el_Tenant_TEC_vinculado()
    {
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec)).Should().BeEmpty(
            "ni siquiera su evidencia colgada del contrato vinculado a otro Tenant TEC");

        // La conexión puede escribir app.tenant_id, pero no firmar el contexto: el Tenant TEC sale del token.
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioOtroTec, $"SET LOCAL app.tenant_id = '{_tec.Id}';")).Should().BeEmpty();
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioTec)).Should().NotBeEmpty("control: con su propio token, el Tenant TEC sí lee");
    }

    [Fact]
    public async Task Bajo_un_Operador_CAE_externo_solo_cuenta_el_Tenant_activo_y_nunca_el_de_origen()
    {
        (await LeerComoRuntimeAsync(_otroTec.Id, _usuarioTec, tenantOrigen: _tec.Id)).Should().BeEmpty(
            "el Tenant TEC es el activo del contexto, no el de origen de la persona (operación ≠ propiedad)");
        (await LeerComoRuntimeAsync(_tec.Id, _usuarioOtroTec, tenantOrigen: _otroTec.Id)).Should().HaveCount(Legibles);
    }

    [Theory]
    [InlineData(FuncionAnterior)]
    [InlineData(Funcion)]
    [InlineData(ConEnlaces)]
    [InlineData(ConEquivalencias)]
    [InlineData(ConGenerales)]
    public async Task Sin_contexto_firmado_o_sin_usuario_lanza_42501(string firma)
    {
        if (firma == FuncionAnterior) await CompatibilidadLecturaAnterior.RestaurarAsync(_cadena);
        foreach (var firmar in new Func<NpgsqlConnection, NpgsqlTransaction, Task>[]
                 {
                     (_, _) => Task.CompletedTask,
                     (conexion, transaccion) => ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, local: true, transaccion: transaccion),
                 })
        {
            await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
            await conexion.OpenAsync();
            await using var transaccion = await conexion.BeginTransactionAsync();
            await firmar(conexion, transaccion);
            await using var comando = new NpgsqlCommand($"SELECT * FROM {firma};", conexion, transaccion);

            var excepcion = await Assert.ThrowsAsync<PostgresException>(() => comando.ExecuteNonQueryAsync());

            excepcion.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "«sin contexto» no es «sin veredictos»");
            excepcion.MessageText.Should().Contain("Sin contexto firmado", "lo niega la comprobación del contexto, no el privilegio");
        }
    }

    private const string ConGenerales = "public.app_inbound_tec_veredictos_v5()";

    [Fact]
    public async Task La_v5_solo_agrega_los_niveles_que_conservan_el_general_y_no_infiere_un_destino_si_falta_el_original()
    {
        (await ColumnasAsync(ConGenerales)).Should().Equal((await ColumnasAsync(ConEquivalencias)).Append("GeneralesAdmitidos"));
        var filas = await ComoRuntimeAsync(_tec.Id, _usuarioTec,
            $"SELECT \"GeneralesAdmitidos\" FROM {ConGenerales};", async lector =>
            {
                var total = 0;
                while (await lector.ReadAsync())
                {
                    lector.GetFieldValue<Guid[]>(0).Should().BeEmpty();
                    total++;
                }
                return total;
            });
        filas.Should().Be(Legibles);
    }

    [Fact]
    public async Task Ninguna_columna_del_resultado_identifica_a_una_persona()
    {
        string[] columnas =
        [
            "ContratoAccesoId", "DocumentoOrigenId", "TipoDocumentoId", "Estado", "CausaRechazo", "MotivoRechazo", "FechaVeredictoUtc",
            "FechaEmision", "FechaVencimiento", "TipoTceAdmiteTolerancia"
        ];
        string[] conEnlaces = [.. columnas, "Revisiones", "DocumentoAnteriorId", "TipoPropioBajaId", "TrabajadorBajaId", "EmpresaBajaId", "CreadoBajaEnUtc"];
        (await ColumnasAsync(ConEquivalencias)).Should().Equal([.. conEnlaces, "RequisitosPorEquivalencia", "EquivalenciaReservada"]);
        (await ColumnasAsync(ConEnlaces)).Should().Equal(conEnlaces);
        (await ColumnasAsync(Funcion)).Should().Equal(columnas.Append("Revisiones"));
        (await ColumnasAsync(FuncionAnterior)).Should().Equal(columnas);
    }

    [Theory]
    [InlineData(FuncionAnterior)]
    [InlineData(Funcion)]
    [InlineData(ConEnlaces)]
    [InlineData(ConEquivalencias)]
    [InlineData(ConGenerales)]
    public async Task Es_SECURITY_DEFINER_con_search_path_fijo_y_solo_la_ejecuta_el_runtime(string firma)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand($"""
            SELECT p.prosecdef, p.proconfig, p.provolatile::text, p.pronargs,
                   p.proowner = (SELECT c.relowner FROM pg_class c WHERE c.oid = 'public."EvidenciasInbound"'::regclass),
                   COALESCE((SELECT bool_or(a.grantee = 0) FROM aclexplode(p.proacl) a), true),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE')
            FROM pg_proc p WHERE p.oid = '{firma}'::regprocedure;
            """, conexion);

        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        lector.GetBoolean(0).Should().BeTrue("sin SECURITY DEFINER no leería nada del Tenant TCE");
        lector.GetFieldValue<string[]>(1).Should().Equal(["search_path=pg_catalog, pg_temp"]);
        lector.GetString(2).Should().Be("v", "compara el inicio de la línea con clock_timestamp(), como el gate DN-7");
        lector.GetInt16(3).Should().Be(0, "ningún parámetro elige el Tenant TEC");
        lector.GetBoolean(4).Should().BeTrue("lee con el propietario de las tablas");
        lector.GetBoolean(5).Should().BeFalse("PUBLIC no la ejecuta");
        lector.GetBoolean(6).Should().Be(firma != FuncionAnterior, "la v1 queda retirada y los lectores vigentes conservan ejecución");
        lector.GetBoolean(7).Should().BeFalse("Soporte TALVEG no lee los veredictos de un Tenant TEC");
        lector.GetBoolean(8).Should().BeFalse();
    }

    [Fact]
    public async Task El_Down_vuelve_a_la_funcion_sin_consumidor_y_el_Up_deja_el_catalogo_migrado()
    {
        await CompatibilidadLecturaAnterior.RestaurarAsync(_cadena);
        // Sin IMigrator: el SQL de la migración sobre el catálogo ya migrado, en una transacción que se deshace.
        var migracion = new LecturaVeredictosTecPorAsignacion();
        var reingreso = new AnadeTratamientoRequisitosReingresoInbound();
        var porNivel = new VeredictosTecPorNivel();
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();

        // La corrección de conclusiones reescribe las funciones después: se deshace primero y se repone al final.
        var conCorreccion = (await CatalogoAsync(conexion, transaccion, Funcion), await CatalogoAsync(conexion, transaccion, FuncionAnterior));
        await EjecutarAsync(conexion, transaccion, CorreccionEvidenciasInbound.MostrarConclusionRechazada);
        var migrada = await CatalogoAsync(conexion, transaccion, Funcion);
        var compatible = await CatalogoAsync(conexion, transaccion, FuncionAnterior);
        migrada.Runtime.Should().BeTrue("control: el catálogo migrado");
        migrada.Definicion.Should().Contain("\"Revisiones\" text");

        // Las columnas de IN-48 permanecen. Se deshacen y restauran solo las funciones, en el orden de las migraciones.
        foreach (var operacion in porNivel.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        await using (var retirada = new NpgsqlCommand($"SELECT to_regprocedure('{Funcion}') IS NULL", conexion, transaccion))
            (await retirada.ExecuteScalarAsync()).Should().Be(true);
        var sinNiveles = await CatalogoAsync(conexion, transaccion, FuncionAnterior);
        sinNiveles.Should().Be(compatible, "el Down de la v2 conserva intacta la v1");
        sinNiveles.Propietario.Should().Be(migrada.Propietario);
        sinNiveles.Definicion.Should().NotContain("\"Revisiones\" text");
        foreach (var operacion in reingreso.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        var sinReingreso = await CatalogoAsync(conexion, transaccion, FuncionAnterior);
        sinReingreso.Definicion.Should().NotContain("SubidoEnUtc");
        foreach (var operacion in migracion.DownOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        var anterior = await CatalogoAsync(conexion, transaccion, FuncionAnterior);
        anterior.Propietario.Should().Be(migrada.Propietario);
        anterior.Runtime.Should().BeFalse("el Down la deja como EndureceFuncionesDefinerInbound: sin EXECUTE para el runtime");
        (anterior.Soporte || anterior.Aprovisionamiento || anterior.Public).Should().BeFalse();
        anterior.Definicion.Should().NotContain("app_inbound_trabajadores_del_contrato").And.NotContain("\"TipoDocumentoId\" uuid")
            .And.NotContain("\"FechaEmision\" date").And.NotContain("\"FechaVencimiento\" date")
            .And.Contain("\"ParticipacionesContratoAcceso\" pa", "el texto por participación");

        foreach (var operacion in migracion.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        (await CatalogoAsync(conexion, transaccion, FuncionAnterior)).Should().Be(sinReingreso);
        foreach (var operacion in reingreso.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        (await CatalogoAsync(conexion, transaccion, FuncionAnterior)).Should().Be(sinNiveles);
        foreach (var operacion in porNivel.UpOperations.OfType<SqlOperation>())
            await EjecutarAsync(conexion, transaccion, operacion.Sql);
        (await CatalogoAsync(conexion, transaccion, FuncionAnterior)).Should().Be(compatible);
        (await CatalogoAsync(conexion, transaccion, Funcion)).Should().Be(migrada, "el Up deja exactamente el catálogo migrado");
        await EjecutarAsync(conexion, transaccion, CorreccionEvidenciasInbound.OcultarConclusionRechazada);
        (await CatalogoAsync(conexion, transaccion, Funcion), await CatalogoAsync(conexion, transaccion, FuncionAnterior)).Should().Be(conCorreccion);

        await transaccion.RollbackAsync();
    }

    [Fact]
    public async Task El_lector_de_Infrastructure_traduce_las_filas_de_la_funcion()
    {
        var nivel = await DeclararEquivalenciasAsync();
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: _tec.Id, tenantOrigenId: _tec.Id, usuarioId: _usuarioTec,
            local: true, transaccion: transaccion);
        var tenant = new TenantActualAmbiental { TenantId = _tec.Id };
        await using var contexto = new CaeManagerDbContext(
            new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(conexion).Options, new EphemeralDataProtectionProvider(), tenant);
        await contexto.Database.UseTransactionAsync(transaccion);

        ILectorVeredictosTec lector = new LectorVeredictosTecEnBase(contexto);
        lector.DevuelveCoberturaPorEquivalencia.Should().BeTrue();
        var veredictos = await lector.VeredictosAsync();
        var enlazados = await lector.VeredictosConEnlacesAsync();
        enlazados.Select(f => f.Veredicto).Should().BeEquivalentTo(veredictos);
        enlazados.Single(f => f.Veredicto.DocumentoOrigenId == _docAceptado)
            .RequisitosPorEquivalencia.Should().Equal(nivel.DelCentro);
        enlazados.Should().OnlyContain(f => f.DocumentoAnteriorId == null);

        veredictos.Should().HaveCount(Legibles);
        veredictos.Single(v => v.DocumentoOrigenId == _docRechazado).Should().Be(new VeredictoTecDto(
            _activo, _docRechazado, _formacion, EstadoVeredictoTec.Rechazada, CausaRechazoEvidenciaInbound.Ilegible,
            "El escaneo no se lee en la segunda página.", Rechazada, EmisionEvidencia, VencimientoEvidencia,
            TipoTceAdmiteTolerancia: false));
        veredictos.Single(v => v.DocumentoOrigenId == _docIncompleto).Should().Be(new VeredictoTecDto(
            _activo, _docIncompleto, _formacion, EstadoVeredictoTec.Rechazada, CausaRechazoEvidenciaInbound.Incompleto,
            "Falta la segunda página.", Rechazada, EmisionEvidencia, VencimientoEvidencia, TipoTceAdmiteTolerancia: false));
        veredictos.Single(v => v.DocumentoOrigenId == _docAceptado).Should().Be(new VeredictoTecDto(
            _activo, _docAceptado, _formacion, EstadoVeredictoTec.Aceptada, null, null, Validada, EmisionEvidencia, VencimientoEvidencia,
            TipoTceAdmiteTolerancia: false));
        veredictos.Where(v => _deSalud.ContainsValue(v.DocumentoOrigenId)).Should().HaveCount(_deSalud.Count).And.OnlyContain(
            v => v.Estado == EstadoVeredictoTec.Rechazada && v.CausaRechazo == null && v.MotivoRechazo == null
                && v.FechaEmision == null && v.FechaVencimiento == null && !v.TipoTceAdmiteTolerancia);
    }

    private sealed record Fila(
        Guid ContratoAccesoId, Guid DocumentoOrigenId, Guid TipoDocumentoId, string Estado, string? CausaRechazo, string? MotivoRechazo,
        DateTime FechaVeredictoUtc, DateOnly? FechaEmision, DateOnly? FechaVencimiento);

    private sealed record Catalogo(string Definicion, string Propietario, string Acl, bool Runtime, bool Soporte, bool Aprovisionamiento, bool Public);

    private async Task<List<Fila>> LeerComoRuntimeAsync(Guid tenant, Guid usuario, string? antes = null, Guid? tenantOrigen = null)
    {
        await using var conexion = new NpgsqlConnection(BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena));
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await ContextoRlsDePruebas.FijarAsync(conexion, tenantId: tenant, tenantOrigenId: tenantOrigen ?? tenant, usuarioId: usuario,
            local: true, transaccion: transaccion);

        await using (var identidad = new NpgsqlCommand("SELECT session_user::text || '/' || current_user::text;", conexion, transaccion))
            ((string)(await identidad.ExecuteScalarAsync())!).Should().Be("cae_app_runtime/cae_app_runtime");
        if (antes is not null)
        {
            await using var previo = new NpgsqlCommand(antes, conexion, transaccion);
            await previo.ExecuteNonQueryAsync();
        }

        await using var comando = new NpgsqlCommand($"SELECT * FROM {Funcion};", conexion, transaccion);
        var filas = new List<Fila>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
        {
            filas.Add(new Fila(
                lector.GetGuid(0), lector.GetGuid(1), lector.GetGuid(2), lector.GetString(3),
                lector.IsDBNull(4) ? null : lector.GetString(4), lector.IsDBNull(5) ? null : lector.GetString(5),
                lector.GetFieldValue<DateTime>(6), lector.IsDBNull(7) ? null : lector.GetFieldValue<DateOnly>(7),
                lector.IsDBNull(8) ? null : lector.GetFieldValue<DateOnly>(8)));
        }

        return filas;
    }

    private async Task<List<string>> ColumnasAsync(string firma)
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT a.nombre
              FROM pg_proc p, unnest(p.proargnames, p.proargmodes) WITH ORDINALITY AS a(nombre, modo, orden)
             WHERE p.oid = '{firma}'::regprocedure AND a.modo = 't'
             ORDER BY a.orden;
            """, conexion);
        var columnas = new List<string>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            columnas.Add(lector.GetString(0));
        return columnas;
    }

    private static async Task<Catalogo> CatalogoAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion, string firma)
    {
        await using var comando = new NpgsqlCommand(
            $"""
            SELECT pg_get_functiondef(p.oid), pg_get_userbyid(p.proowner), COALESCE(p.proacl::text, ''),
                   has_function_privilege('cae_app_runtime', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_soporte', p.oid, 'EXECUTE'),
                   has_function_privilege('cae_app_aprovisionamiento', p.oid, 'EXECUTE'),
                   p.proacl IS NULL OR EXISTS (SELECT 1 FROM aclexplode(p.proacl) a WHERE a.grantee = 0)
              FROM pg_proc p WHERE p.oid = '{firma}'::regprocedure;
            """, conexion, transaccion);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return new Catalogo(lector.GetString(0), lector.GetString(1), lector.GetString(2), lector.GetBoolean(3), lector.GetBoolean(4),
            lector.GetBoolean(5), lector.GetBoolean(6));
    }

    private static async Task EjecutarAsync(NpgsqlConnection conexion, NpgsqlTransaction transaccion, string sql)
    {
        await using var comando = new NpgsqlCommand(sql, conexion, transaccion);
        await comando.ExecuteNonQueryAsync();
    }

    private async Task<(string? Causa, string? Motivo)> CausaYMotivoGuardadosAsync(Guid documentoOrigen)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT "CausaRechazo", "MotivoRechazo" FROM public."EvidenciasInbound" WHERE "DocumentoOrigenId" = @documento;""", conexion);
        comando.Parameters.AddWithValue("documento", documentoOrigen);
        await using var lector = await comando.ExecuteReaderAsync();
        (await lector.ReadAsync()).Should().BeTrue();
        return (lector.IsDBNull(0) ? null : lector.GetString(0), lector.IsDBNull(1) ? null : lector.GetString(1));
    }

    private async Task<bool> EvidenciaExisteAsync(Guid documentoOrigen)
    {
        // Identidad propietaria: ve las filas sin la RLS.
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var comando = new NpgsqlCommand(
            """SELECT count(*) FROM public."EvidenciasInbound" WHERE "DocumentoOrigenId" = @documento;""", conexion);
        comando.Parameters.AddWithValue("documento", documentoOrigen);
        return (long)(await comando.ExecuteScalarAsync())! == 1;
    }

    // DNI de prueba con su letra de control: el número de orden y la letra que le toca.
    private static string Dni(int i) => $"{i:D8}{"TRWAGMYFPDXBNJZSQVHLCKE"[i % 23]}";

    private async Task<(Guid Asignado, Guid Pendiente, Guid Retirado, Guid Eliminado, Guid DeOtroContrato, Guid SinAsignacion,
        Guid Anonimizado, Guid Rechazado)> TrabajadoresTecAsync()
    {
        await using var contexto = Contexto(_tec.Id);
        var propia = new Empresa("Montajes Moncayo S.L.", "B10380194");
        contexto.Empresas.Add(propia);
        await contexto.SaveChangesAsync();
        var t = Enumerable.Range(0, 8).Select(i => Trabajador.DeEmpresa(propia.Id, $"Trabajador {i}", "Prueba", Dni(i))).ToArray();
        contexto.Trabajadores.AddRange(t);
        await contexto.SaveChangesAsync();
        return (t[0].Id, t[1].Id, t[2].Id, t[3].Id, t[4].Id, t[5].Id, t[6].Id, t[7].Id);
    }

    // Cada evidencia con su propio Documento de origen (sin FK: es un identificador del Tenant TEC) y su propia autorización.
    private EvidenciaInbound Evidencia(Guid contrato, Guid tenantOrigen, Guid tipo, Guid? trabajador, bool soloConclusion = false,
        ConclusionAptitud conclusion = ConclusionAptitud.NoApto) =>
        EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato, tenantOrigen, Guid.NewGuid(), Guid.NewGuid()), tipo,
            new EvidenciaInbound.Sujeto(trabajador, trabajador is null ? "Montajes Moncayo S.L." : "Trabajador ficticio de Montajes Moncayo",
                trabajador is null ? "B10380194" : "00000000T"),
            EmisionEvidencia, VencimientoEvidencia, soloConclusion,
            soloConclusion ? conclusion : null,
            new EvidenciaInbound.ArchivoCopiado($"{_tce.Id:N}/evidencias/{Guid.NewGuid():N}.pdf", HuellaFicticia),
            _gestorTce, Validada);

    private static ProductoContratado LineaInbound() => ProductoContratado.Contratar(LineaProductoContratado.Inbound,
        "cus_PagadorDeltaSur", TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, DateTime.UtcNow.AddDays(-30), DateTime.UtcNow);

    private CaeManagerDbContext Contexto(Guid tenantId)
    {
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
