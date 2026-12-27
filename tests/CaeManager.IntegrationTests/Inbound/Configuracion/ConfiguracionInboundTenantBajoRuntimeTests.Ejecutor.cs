using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.PendientesValidacion;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
    private readonly RelojAvisos _relojAvisos = new();

    private sealed class RelojAvisos : TimeProvider
    {
        public DateTimeOffset Ahora { get; set; } = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
        public List<(TimeSpan Plazo, Action Vencer)> Plazos { get; } = [];
        public override DateTimeOffset GetUtcNow() => Ahora;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Plazos.Add((dueTime, () => callback(state)));
            return new TemporizadorManual();
        }

        private sealed class TemporizadorManual : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Solo_reciben_los_Gestores_CAE_locales_con_cartera_del_Centro_y_cada_Tenant_TCE_conserva_sus_entregas()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var parcial = await CrearGestorCaeAsync(_tceX.Id);
        var externo = await CrearGestorCaeAsync(_tceY.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], parcial, externo);
        await PrepararEjecucionAsync(_tceY.Id, _usuarioY, _tceX.Id, [externo]);

        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        resultado.Should().BeEquivalentTo(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
        canal.Usuarios.Should().Equal(local);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        (await EjecutarAvisosAsync(_tceY.Id, canal)).Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(local, externo);
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        (await lectura.EntregasAvisoInbound.SingleAsync()).UsuarioId.Should().Be(local);
        (await lectura.ReglasAvisoInbound.CountAsync(r => !r.DeSerie)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Inicio_solo_valora_el_cliente_empresarial_de_la_operacion_que_sigue_vigente(bool restringirCentros)
    {
        _relojAvisos.Ahora = DateTimeOffset.UtcNow;
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Aviso", PautaAvisoInbound.Vencimiento(7), hoy, true);
        regla.EditarMensaje(false, true, "Aviso", "Revisa los requisitos.");
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], parcial: local, regla: regla);
        var otro = await AgregarSegundoCentroAsync();
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba())).Entregados.Should().Be(2);

        await using var datos = Contexto(_tceX.Id);
        var operacion = await datos.AsignacionesOperacion.SingleAsync(o => o.AmbitoRelacionClienteId == otro.ClienteEmpresarialId);
        var cartera = await datos.AsignacionesCartera.SingleAsync(c => c.AsignacionOperacionId == operacion.Id);
        cartera.Cerrar(MotivoCierreAsignacion.Revocada, _relojAvisos.Ahora.UtcDateTime);
        await datos.SaveChangesAsync();

        var lector = new LecturasDelCentro(otro.CentroId);
        await using var lectura = Contexto(_tceX.Id, local, lector: lector);
        var repositorio = new ReglasAvisoInboundRepository(lectura);
        var sinFiltros = await repositorio.CentrosConContrato(_tceX.Id, hoy).OrderBy(c => c.Nombre).ThenBy(c => c.Id).ToListAsync();
        sinFiltros.Should().HaveCount(2).And.Contain(c => c.Id == otro.CentroId);
        var lecturasSinFiltros = lector.LecturasDelCatalogo.Single();
        lector.LecturasDelCatalogo.Clear();
        var usuario = new CurrentUserServiceFalso(local, Roles.GestorCae, _tceX.Id);
        var tenant = new TenantActualAmbiental { TenantId = _tceX.Id };
        IAlcanceDatosService alcanceDatos = restringirCentros
            ? new AlcanceDatosService(lectura, usuario, tenant, new SesionPrivilegiadaAusente())
            : new AlcanceDatosServiceFalso();
        if (!restringirCentros)
            (await alcanceDatos.ObtenerCentroIdsParaGestionAsync()).Should().BeNull();
        var consulta = new ObtenerAvisosInternosAlInicioQueryHandler(tenant, usuario,
            new ActorAvisos(ActorAuditoria.Normal(local)), new AutorizacionInboundQuePermite(), new LineaVigente(),
            alcanceDatos, repositorio, _relojAvisos, new(true));
        var resultado = await consulta.Handle(new(), default);
        resultado.Elementos.Should().ContainSingle().Which.Centro.Should().Be("Nave");
        lector.LecturasDelCatalogo.Should().ContainSingle().Which.Should().Be(lecturasSinFiltros - 1,
            "el otro Centro debe quedar fuera de la consulta antes de comprobar la visibilidad en memoria");
        lector.Consultas.Should().Be(0);
        lector.LecturasDeAvisos.Should().Be(1);
    }

    private async Task<CentroDeAvisosInbound> AgregarSegundoCentroAsync()
    {
        await using var datos = Contexto(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var otra = await datos.Empresas.SingleAsync(e => e.RazonSocial == "Otra empresa");
        var centro = new Centro(otra.Id, otra.Id, "Almacén");
        datos.Centros.Add(centro);
        await datos.SaveChangesAsync();
        var inicial = await datos.ContratosAcceso.SingleAsync();
        var contrato = ContratoAcceso.Crear(otra.Id, centro.Id, inicial.EmpresaContratistaId, hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tceY.Id);
        datos.ContratosAcceso.Add(contrato);
        var tipo = await datos.TiposDocumento.SingleAsync(t => t.Nombre == "Seguro");
        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        datos.PlantillasRequisitos.Add(plantilla);
        await datos.SaveChangesAsync();
        datos.EvidenciasInbound.Add(EvidenciaParaAviso(contrato.Id, _tceY.Id, tipo.Id, _usuarioX, hoy.AddDays(7)));
        await datos.SaveChangesAsync();
        return new(centro.Id, otra.Id);
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("texto")]
    [InlineData("resumenTrasMedianoche")]
    [InlineData("vencido")]
    [InlineData("centro")]
    [InlineData("cartera")]
    [InlineData("rol")]
    [InlineData("desactivacion")]
    public async Task El_Inicio_y_el_reintento_de_correo_revalidan_la_misma_ocurrencia(string cambio)
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var dia = DiaDeNegocio.Hoy(_relojAvisos);
        var resumen = cambio == "resumenTrasMedianoche";
        var pauta = resumen ? PautaAvisoInbound.ResumenSemanal(dia.DayOfWeek) : PautaAvisoInbound.Vencimiento(7);
        var regla = ReglaAvisoTenantInbound.Propia("Aviso", pauta, dia, true);
        regla.EditarMensaje(true, true, "Aviso", "Revisa los requisitos.");
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla, diasParaVencer: resumen ? 0 : 7);

        var inicial = new CanalDePrueba { AceptarCorreo = false };
        (await EjecutarAvisosAsync(_tceX.Id, inicial)).Entregados.Should().Be(1);
        inicial.Canales.Should().BeEquivalentTo([CanalAvisoInbound.InicioSesion, CanalAvisoInbound.Correo]);
        var esperado = new AvisoInternoAlInicioDto(resumen ? null : EstadoParaAvisoInbound.Vigente, "Nave", dia,
            resumen ? null : dia.AddDays(7));
        (await LeerInicioAsync()).Should().Equal(esperado);

        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var id = await datos.AvisosProgramados.Select(a => a.Id).SingleAsync();
        await EnvejecerReservaAsync(id);
        switch (cambio)
        {
            case "texto":
                var editable = await datos.ReglasAvisoInbound.SingleAsync(r => r.Id == regla.Id);
                editable.Editar("Nuevo nombre", pauta, dia);
                editable.EditarMensaje(true, true, "Otro asunto", "Otro cuerpo");
                break;
            case "resumenTrasMedianoche":
                _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
                break;
            case "vencido":
                _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(8);
                break;
            case "centro":
                (await datos.Centros.SingleAsync()).MarcarComoEliminado(_usuarioX);
                break;
            case "cartera":
                var cartera = await datos.AsignacionesCartera.SingleAsync(c => c.UsuarioId == local);
                cartera.Cerrar(MotivoCierreAsignacion.Revocada, _relojAvisos.Ahora.UtcDateTime);
                break;
            case "rol":
                datos.UserRoles.Remove(await datos.UserRoles.SingleAsync(r => r.UserId == local));
                break;
            case "desactivacion":
                (await datos.Users.SingleAsync(u => u.Id == local)).LockoutEnd = _relojAvisos.Ahora.AddYears(100);
                break;
        }
        await datos.SaveChangesAsync();

        var vigente = cambio is "vigente" or "texto" || resumen;
        var inicio = await LeerInicioAsync();
        var correo = new CanalDePrueba();
        var reintento = await EjecutarAvisosAsync(_tceX.Id, correo);
        reintento.Programados.Should().Be(0);
        reintento.Descartados.Should().Be(vigente ? 0 : 1);
        reintento.Entregados.Should().Be(vigente ? 1 : 0);
        inicio.Should().HaveCount(reintento.Entregados);
        if (vigente)
        {
            inicio.Should().Equal(esperado);
            correo.Canales.Should().Equal(CanalAvisoInbound.Correo);
        }
        else
            correo.Canales.Should().BeEmpty();

        async Task<IReadOnlyList<AvisoInternoAlInicioDto>> LeerInicioAsync()
        {
            await using var lectura = Contexto(_tceX.Id, local);
            var usuario = new CurrentUserServiceFalso(local, Roles.GestorCae, _tceX.Id);
            return (await new ObtenerAvisosInternosAlInicioQueryHandler(new TenantActualAmbiental { TenantId = _tceX.Id },
                usuario, new ActorAvisos(ActorAuditoria.Normal(local)), new AutorizacionInboundQuePermite(),
                new LineaVigente(), new AlcanceDatosServiceFalso(), new ReglasAvisoInboundRepository(lectura),
                _relojAvisos, new(true)).Handle(new(), default)).Elementos;
        }
    }

    [Theory]
    [InlineData("canal")]
    [InlineData("pauta")]
    [InlineData("centros")]
    public async Task La_revision_nueva_recupera_solo_lo_pendiente_del_mismo_dia(string cambio)
    {
        _relojAvisos.Ahora = DateTimeOffset.UtcNow;
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var regla = ReglaAvisoTenantInbound.Propia("Aviso", PautaAvisoInbound.Vencimiento(7), hoy, true);
        regla.EditarMensaje(true, true, "Aviso", "Revisa los requisitos.");
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        var primero = new CanalDePrueba { AceptarCorreo = false };
        (await EjecutarAvisosAsync(_tceX.Id, primero)).Entregados.Should().Be(1);

        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var editable = await datos.ReglasAvisoInbound.SingleAsync(r => r.Id == regla.Id);
        if (cambio == "canal")
            editable.EditarMensaje(true, false, "Aviso", "Revisa los requisitos.");
        else if (cambio == "pauta")
            editable.Editar(editable.Nombre, PautaAvisoInbound.Vencimiento(7, 2), hoy);
        else
        {
            var id = await datos.Centros.Select(c => c.Id).SingleAsync();
            editable.EditarCentrosVisibles(false, [id], new HashSet<Guid> { id }, hoy, true);
        }
        await datos.SaveChangesAsync();

        var segundo = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, segundo);
        resultado.Programados.Should().Be(1);
        resultado.Entregados.Should().Be(1);
        segundo.Canales.Should().Equal(CanalAvisoInbound.Correo);
        (await EjecutarAvisosAsync(_tceX.Id, segundo)).Programados.Should().Be(0);
        var avisos = await datos.AvisosProgramados.AsNoTracking().Include(a => a.Entregas).ToListAsync();
        avisos.Should().HaveCount(2);
        avisos.Single(a => a.Estado == EstadoEntregaAvisoInbound.Descartado).MotivoDescarte
            .Should().Be(MotivoDescarteAvisoInbound.RevisionCambiada);
        avisos.Single(a => a.Estado == EstadoEntregaAvisoInbound.Entregado).RevisionProgramada
            .Should().Be(editable.RevisionProgramacion);
        avisos.SelectMany(a => a.Entregas).Where(e => e.Estado == EstadoEntregaAvisoInbound.Entregado)
            .Select(e => e.Canal).Should().BeEquivalentTo([CanalAvisoInbound.InicioSesion, CanalAvisoInbound.Correo]);
    }

    [Theory]
    [InlineData("cartera")]
    [InlineData("desactivacion")]
    [InlineData("correo")]
    [InlineData("renovacion")]
    [InlineData("revision")]
    public async Task Se_revalida_antes_del_segundo_destinatario(string cambio)
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        var canal = new CanalDePrueba(async primero =>
        {
            var otro = primero == uno ? dos : uno;
            await using var escritura = Contexto(_tceX.Id, _usuarioX);
            switch (cambio)
            {
                case "cartera":
                    var cartera = await escritura.AsignacionesCartera.SingleAsync(c => c.UsuarioId == otro);
                    cartera.Cerrar(MotivoCierreAsignacion.Revocada, _relojAvisos.Ahora.UtcDateTime);
                    break;
                case "desactivacion":
                    (await escritura.Users.SingleAsync(u => u.Id == otro)).LockoutEnd = _relojAvisos.Ahora.AddYears(100);
                    break;
                case "correo":
                    (await escritura.Users.SingleAsync(u => u.Id == otro)).EmailConfirmed = false;
                    break;
                case "renovacion":
                    _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(1);
                    // Un dato de partida, no el registro del Tenant TCE: sin usuario no se exige el original legible.
                    await using (var siembra = Contexto(_tceX.Id))
                    {
                        var evidencia = await siembra.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null);
                        siembra.EvidenciasInbound.Add(EvidenciaParaAviso(evidencia.ContratoAccesoId,
                            evidencia.TenantOrigenId, evidencia.TipoDocumentoId, _usuarioX, DiaDeNegocio.Hoy(_relojAvisos).AddDays(90)));
                        await siembra.SaveChangesAsync();
                    }
                    break;
                case "revision":
                    (await escritura.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie)).CambiarEstado(false, DiaDeNegocio.Hoy(_relojAvisos));
                    break;
            }
            await escritura.SaveChangesAsync();
            return true;
        });

        await EjecutarAvisosAsync(_tceX.Id, canal);
        canal.Usuarios.Should().ContainSingle();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        var entregas = await lectura.EntregasAvisoInbound.ToListAsync();
        entregas.Should().HaveCount(2);
        // Una revisión invalida incluso el intento aún sin confirmar.
        entregas.Count(e => e.Estado == EstadoEntregaAvisoInbound.Descartado).Should().Be(cambio == "revision" ? 2 : 1);
        var esperado = cambio switch
        {
            "revision" => MotivoDescarteAvisoInbound.RevisionCambiada,
            "renovacion" => MotivoDescarteAvisoInbound.HechoNoVigente,
            "correo" => MotivoDescarteAvisoInbound.CanalNoVigente,
            _ => MotivoDescarteAvisoInbound.DestinatarioNoVigente,
        };
        entregas.Where(e => e.Estado == EstadoEntregaAvisoInbound.Descartado)
            .Should().OnlyContain(e => e.MotivoDescarte == esperado);
        if (cambio != "revision")
            entregas.Single(e => e.Estado == EstadoEntregaAvisoInbound.Entregado).UsuarioId.Should().Be(canal.Usuarios.Single());
    }

    [Fact]
    public async Task Sin_correo_confirmado_solo_se_programa_inicio_de_sesion_y_no_se_pasa_la_direccion()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using (var escritura = Contexto(_tceX.Id, _usuarioX))
        {
            (await escritura.Users.SingleAsync(u => u.Id == local)).EmailConfirmed = false;
            (await escritura.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie)).EditarMensaje(true, true, "Aviso", "Revisa los requisitos.");
            await escritura.SaveChangesAsync();
        }

        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Should().BeEquivalentTo(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
        canal.Usuarios.Should().Equal(local);
        canal.Canales.Should().Equal(CanalAvisoInbound.InicioSesion);
        canal.RecibioDireccion.Should().BeFalse();
    }

    [Fact]
    public async Task El_fallo_de_un_destinatario_deja_solo_su_entrega_pendiente()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        var primero = true;
        var canal = new CanalDePrueba(_ =>
        {
            if (!primero)
                return Task.FromResult(true);
            primero = false;
            throw new InvalidOperationException("Fallo del canal.");
        });

        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        resultado.Entregados.Should().Be(1);
        resultado.Fallidos.Should().Be(1);
        resultado.FallosPorTipo.Should().ContainSingle().Which.Key.Should().Be(nameof(InvalidOperationException));
        canal.Usuarios.Should().BeEquivalentTo(new[] { uno, dos });
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        var aviso = await lectura.AvisosProgramados.Include(a => a.Entregas).SingleAsync();
        aviso.Estado.Should().Be(EstadoEntregaAvisoInbound.EnCurso);
        aviso.Entregas.Single(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente).UsuarioId.Should().Be(canal.Usuarios[0]);
        aviso.Entregas.Single(e => e.Estado == EstadoEntregaAvisoInbound.Entregado).UsuarioId.Should().Be(canal.Usuarios[1]);
    }

    [Fact]
    public async Task La_cota_tambien_limita_los_intentos_de_un_solo_aviso_y_un_canal_cerrado_no_confirma()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        var canal = new CanalDePrueba(_ => Task.FromResult(false));
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, 1);
        resultado.Fallidos.Should().Be(1);
        resultado.FallosPorTipo["CanalCerrado"].Should().Be(1);
        resultado.Entregados.Should().Be(0);
        canal.Usuarios.Should().ContainSingle();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        (await lectura.EntregasAvisoInbound.CountAsync(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)).Should().Be(2);
    }

    [Fact]
    public async Task Un_aviso_sin_destinos_pendientes_no_consume_la_cota_del_resumen_nuevo()
    {
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var regla = ReglaAvisoTenantInbound.Propia("Aviso", PautaAvisoInbound.Vencimiento(7), hoy, true);
        regla.EditarMensaje(true, true, regla.Asunto, regla.Cuerpo);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        var primero = new CanalDePrueba { AceptarCorreo = false };
        (await EjecutarAvisosAsync(_tceX.Id, primero)).Entregados.Should().Be(1);

        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var editable = await datos.ReglasAvisoInbound.SingleAsync(r => r.Id == regla.Id);
        editable.EditarMensaje(false, true, editable.Asunto, editable.Cuerpo);
        // Los resúmenes se programan después de los avisos individuales.
        var resumen = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(hoy.DayOfWeek), hoy, true);
        datos.ReglasAvisoInbound.Add(resumen);
        await datos.SaveChangesAsync();

        var segundo = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, segundo, limite: 1)).Programados.Should().Be(1);
        segundo.Canales.Should().Equal(CanalAvisoInbound.Correo);
        (await datos.AvisosProgramados.SingleAsync(a => a.ReglaId == resumen.Id)).Estado
            .Should().Be(EstadoEntregaAvisoInbound.Entregado);
    }

    [Fact]
    public async Task La_cota_limita_las_altas_y_los_intentos_y_la_siguiente_pasada_continua_sin_duplicar()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using (var escritura = Contexto(_tceX.Id, _usuarioX))
        {
            escritura.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Segunda", PautaAvisoInbound.Vencimiento(7),
                DiaDeNegocio.Hoy(_relojAvisos), true));
            await escritura.SaveChangesAsync();
        }

        var canal = new CanalDePrueba();
        for (var i = 0; i < 2; i++)
            (await EjecutarAvisosAsync(_tceX.Id, canal, 1)).Should().BeEquivalentTo(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
        (await EjecutarAvisosAsync(_tceX.Id, canal, 1)).Should().BeEquivalentTo(new ResultadoAvisosInternosInbound(0, 0, 0, 0));
        canal.Usuarios.Should().Equal(local, local);
    }

    [Theory]
    [InlineData(ModoCadena.Apagada)]
    [InlineData(ModoCadena.SoloProponer)]
    public async Task Activar_C1_reabre_hoy_sin_editar_reglas_ni_duplicar_canales(ModoCadena inicial)
    {
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var regla = ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), hoy, true);
        regla.EditarMensaje(true, true, regla.Asunto, regla.Cuerpo);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        var canal = new CanalDePrueba();
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, inicial, _usuarioX, _relojAvisos.Ahora.UtcDateTime));
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(hoy);

        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, _relojAvisos.Ahora.UtcDateTime));
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        canal.Canales.Should().BeEquivalentTo([CanalAvisoInbound.InicioSesion, CanalAvisoInbound.Correo]);
        var aviso = await datos.AvisosProgramados.Include(a => a.Entregas).SingleAsync();
        aviso.DiaPrevisto.Should().Be(hoy);
        aviso.Entregas.Should().HaveCount(2);
    }

    [Fact]
    public async Task Reactivar_C1_entre_dos_pasadas_del_mismo_dia_programa_la_renovacion_una_sola_vez()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], diasParaVencer: 6);
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Apagada, _usuarioX, _relojAvisos.Ahora.UtcDateTime));

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(1);
        // Un dato de partida, no el registro del Tenant TCE: sin usuario no se exige el original legible.
        await using (var escritura = Contexto(_tceX.Id))
        {
            var anterior = await escritura.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null);
            escritura.EvidenciasInbound.Add(EvidenciaParaAviso(anterior.ContratoAccesoId,
                anterior.TenantOrigenId, anterior.TipoDocumentoId, _usuarioX, DiaDeNegocio.Hoy(_relojAvisos).AddDays(7)));
            await escritura.SaveChangesAsync();
        }

        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, _relojAvisos.Ahora.UtcDateTime));
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        (await datos.AvisosProgramados.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reactivar_C1_en_la_medianoche_de_Madrid_no_recupera_ayer_aunque_cambien_las_reglas(bool cambiarReglas)
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        var canal = new CanalDePrueba();
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Apagada, _usuarioX, _relojAvisos.Ahora.UtcDateTime));
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos).AddDays(1);
        _relojAvisos.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(hoy));
        await GuardarCambioAsync(_tceX.Id, _usuarioX,
            c => c.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, _usuarioX, _relojAvisos.Ahora.UtcDateTime));
        if (cambiarReglas)
        {
            await using var escritura = Contexto(_tceX.Id, _usuarioX);
            escritura.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Otra", PautaAvisoInbound.Vencimiento(3), hoy, true));
            await escritura.SaveChangesAsync();
        }

        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        canal.Canales.Should().BeEmpty();
        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.AvisosProgramados.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_huella_anterior_al_despliegue_no_recorta_la_recuperacion_de_C1(bool conHistorial)
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var inicio = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), inicio, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla, diasParaVencer: 8,
            conHistorialC1: conHistorial);
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        (await datos.CambiosConfiguracionInbound.AnyAsync()).Should().Be(conHistorial);
        var version = FormattableString.Invariant($"{regla.Id:N}/{regla.RevisionProgramacion}");
        var antigua = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).CompletarPasada(inicio, antigua);
        await datos.SaveChangesAsync();

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(3);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(1);
        (await datos.AvisosProgramados.SingleAsync()).DiaPrevisto.Should().Be(inicio.AddDays(1));
    }

    [Fact]
    public async Task La_programacion_completa_no_vuelve_a_valorar_los_Centros_hasta_el_dia_siguiente()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id);
        var lector = new LecturasDelCentro(await datos.Centros.Select(c => c.Id).SingleAsync());
        var canal = new CanalDePrueba();

        (await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector)).Entregados.Should().Be(1);
        var primera = lector.Consultas;
        primera.Should().BePositive();
        (await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector)).Fallidos.Should().Be(0);
        lector.Consultas.Should().Be(primera);
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector)).Fallidos.Should().Be(0);
        lector.Consultas.Should().BeGreaterThan(primera);
    }

    [Fact]
    public async Task Un_Centro_inaccesible_no_impide_el_resumen_de_los_demas_y_se_declara_incompleto()
    {
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(hoy.DayOfWeek), hoy, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        await using var datos = Contexto(_tceX.Id);
        var inicial = await datos.ContratosAcceso.SingleAsync();
        var otro = new Centro(inicial.ClienteEmpresarialId, inicial.ClienteEmpresarialId, "Almacén");
        datos.Centros.Add(otro);
        var contrato = ContratoAcceso.Crear(inicial.ClienteEmpresarialId, otro.Id, inicial.EmpresaContratistaId,
            hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(_tceY.Id);
        datos.ContratosAcceso.Add(contrato);
        await datos.SaveChangesAsync();

        var lector = new LecturasDelCentro(otro.Id, fallar: true);
        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector);
        resultado.Exclusiones["ResumenIncompleto"].Should().Be(1);
        resultado.FallosPorTipo[nameof(InvalidOperationException)].Should().BePositive();
        resultado.Entregados.Should().Be(1);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().BeNull();
        (await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector)).Fallidos.Should().BePositive();
        canal.Usuarios.Should().Equal(local);
    }

    [Fact]
    public async Task El_resumen_reserva_al_destinatario_del_centro_no_leido_y_solo_confirma_tras_revalidarlo()
    {
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var primero = await CrearGestorCaeAsync(_tceX.Id);
        var segundo = await CrearGestorCaeAsync(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(hoy.DayOfWeek), hoy, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [primero], parcial: segundo, regla: regla);
        var otro = await AgregarSegundoCentroAsync();
        var lector = new LecturasDelCentro(otro.CentroId, fallar: true);
        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector);
        resultado.Exclusiones["ResumenIncompleto"].Should().Be(1);
        lector.Consultas.Should().Be(1, "la revalidación no repite la lectura fallida al programar");
        canal.Usuarios.Should().Equal(primero);
        await using var datos = Contexto(_tceX.Id);
        var pendiente = await datos.EntregasAvisoInbound.SingleAsync(e => e.UsuarioId == segundo);
        pendiente.Estado.Should().Be(EstadoEntregaAvisoInbound.Pendiente);
        await EnvejecerReservaAsync(await datos.AvisosProgramados.Select(a => a.Id).SingleAsync());
        var recuperado = await EjecutarAvisosAsync(_tceX.Id, canal);
        recuperado.Programados.Should().Be(0);
        recuperado.Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(primero, segundo);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_reintento_del_resumen_solo_lo_acreditan_los_Centros_con_los_que_se_programo(bool sigueElDeOrigen)
    {
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(hoy.DayOfWeek), hoy, true);
        regla.EditarMensaje(true, false, "Resumen", "Revisa los requisitos.");
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], parcial: local, regla: regla);
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba { AceptarCorreo = false })).Entregados.Should().Be(0);

        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var aviso = await datos.AvisosProgramados.AsNoTracking().SingleAsync();
        var origen = await datos.Centros.SingleAsync();
        aviso.CentrosOrigen.Should().Equal(origen.Id);
        await EnvejecerReservaAsync(aviso.Id);
        // El segundo Centro llega después, con hechos propios y en la cartera del mismo Gestor CAE.
        await AgregarSegundoCentroAsync();
        if (!sigueElDeOrigen)
        {
            origen.MarcarComoEliminado(_usuarioX);
            await datos.SaveChangesAsync();
        }

        var correo = new CanalDePrueba();
        var reintento = await EjecutarAvisosAsync(_tceX.Id, correo);
        reintento.Programados.Should().Be(0);
        reintento.Entregados.Should().Be(sigueElDeOrigen ? 1 : 0);
        reintento.Descartados.Should().Be(sigueElDeOrigen ? 0 : 1);
        correo.Canales.Should().HaveCount(sigueElDeOrigen ? 1 : 0);
        if (!sigueElDeOrigen)
            (await datos.EntregasAvisoInbound.AsNoTracking().SingleAsync()).MotivoDescarte
                .Should().Be(MotivoDescarteAvisoInbound.HechoNoVigente);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task El_resumen_provisional_se_descarta_sin_releer_el_Centro_al_cumplir_una_semana(int dias)
    {
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(hoy.DayOfWeek), hoy, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [], parcial: local, regla: regla);
        var otro = await AgregarSegundoCentroAsync();
        var canal = new CanalDePrueba();
        var inicial = await EjecutarAvisosAsync(_tceX.Id, canal, lector: new LecturasDelCentro(otro.CentroId, fallar: true));
        inicial.Exclusiones["ResumenIncompleto"].Should().Be(1);

        await using var datos = Contexto(_tceX.Id, _usuarioX);
        await EnvejecerReservaAsync(await datos.AvisosProgramados.Select(a => a.Id).SingleAsync());
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(dias);
        // Sin la huella de la única regla activa, la programación reabre el día y lee el Centro de Trabajo.
        var version = FormattableString.Invariant($"{regla.Id:N}/{regla.RevisionProgramacion}");
        var huella = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).CompletarPasada(hoy.AddDays(dias), huella);
        await datos.SaveChangesAsync();
        var lector = new LecturasDelCentro(otro.CentroId, fallar: true);
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector);
        canal.Usuarios.Should().BeEmpty();
        resultado.Programados.Should().Be(0);
        lector.Consultas.Should().Be(dias < 7 ? 1 : 0);
        resultado.Descartados.Should().Be(dias < 7 ? 0 : 1);
        var aviso = await datos.AvisosProgramados.Include(a => a.Entregas).SingleAsync();
        if (dias < 7)
            aviso.Entregas.Single().Estado.Should().Be(EstadoEntregaAvisoInbound.Pendiente);
        else
        {
            aviso.Entregas.Single().MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.HechoNoVigente);
            aviso.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        }
    }

    [Fact]
    public async Task La_espera_del_Centro_conocido_deja_el_segundo_aviso_pendiente_sin_consumir_intentos()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var centroId = await datos.Centros.Select(c => c.Id).SingleAsync();
        datos.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Segunda", PautaAvisoInbound.Vencimiento(7),
            DiaDeNegocio.Hoy(_relojAvisos), true));
        await datos.SaveChangesAsync();

        var espera = new EsperaCentrosAvisos();
        var canal = new CanalDePrueba(_ =>
        {
            espera.Fallo(_tceX.Id, centroId, _relojAvisos.Ahora);
            return Task.FromResult(true);
        });
        (await EjecutarAvisosAsync(_tceX.Id, canal, espera: espera)).Entregados.Should().Be(1);
        var pendiente = await datos.AvisosProgramados.SingleAsync(a => a.Estado == EstadoEntregaAvisoInbound.Pendiente);
        pendiente.Intentos.Should().Be(0);
        pendiente.ReservadoEnUtc.Should().BeNull();

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(5);
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba(), espera: espera)).Entregados.Should().Be(1);
    }

    [Fact]
    public async Task Si_falla_la_revalidacion_no_relee_el_Centro_por_destinatario_ni_durante_la_espera()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        var cerrado = new CanalDePrueba(_ => Task.FromResult(false));
        (await EjecutarAvisosAsync(_tceX.Id, cerrado)).Fallidos.Should().Be(2);
        await using var datos = Contexto(_tceX.Id);
        var id = await datos.AvisosProgramados.Select(a => a.Id).SingleAsync();
        var lector = new LecturasDelCentro(await datos.Centros.Select(c => c.Id).SingleAsync(), fallar: true);
        var espera = new EsperaCentrosAvisos();
        var canal = new CanalDePrueba();

        await EnvejecerReservaAsync(id);
        await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector, espera: espera);
        lector.Consultas.Should().Be(1);
        await EnvejecerReservaAsync(id);
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(4);
        await EjecutarAvisosAsync(_tceX.Id, canal, lector: lector, espera: espera);
        lector.Consultas.Should().Be(1);
        (await datos.EntregasAvisoInbound.CountAsync(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)).Should().Be(2);

        await EnvejecerReservaAsync(id);
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal, espera: espera)).Entregados.Should().Be(2);
        canal.Usuarios.Should().BeEquivalentTo(new[] { uno, dos });
    }

    [Fact]
    public async Task El_centro_fallido_espera_cinco_y_diez_minutos_sin_dar_la_pasada_por_completa()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id);
        var lector = new LecturasDelCentro(await datos.Centros.Select(c => c.Id).SingleAsync(), fallar: true);
        var espera = new EsperaCentrosAvisos();
        async Task<int> Intentar(int minutos)
        {
            _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(minutos);
            var antes = lector.Consultas;
            await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba(), lector: lector, espera: espera);
            return lector.Consultas - antes;
        }

        (await Intentar(0)).Should().BePositive();
        (await Intentar(4)).Should().Be(0);
        (await Intentar(1)).Should().BePositive();
        (await Intentar(9)).Should().Be(0);
        (await Intentar(1)).Should().BePositive();
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().BeNull();
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(20);
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba(), espera: espera)).Entregados.Should().Be(1);
    }

    private sealed class LecturasDelCentro(Guid centroId, bool fallar = false) : DbCommandInterceptor
    {
        public int Consultas { get; private set; }
        public int LecturasDeAvisos { get; private set; }
        public List<int> LecturasDelCatalogo { get; } = [];

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            var sql = command.CommandText;
            if (sql.Contains("\"Centros\"", StringComparison.Ordinal)
                && sql.Contains("\"ContratosAcceso\"", StringComparison.Ordinal)
                && sql.Contains("\"ClienteEmpresarialId\"", StringComparison.Ordinal)
                && sql.Contains("\"Nombre\"", StringComparison.Ordinal)
                && sql.Contains("ORDER BY", StringComparison.Ordinal))
                LecturasDelCatalogo.Add(eventData.ReadCount);
            return base.DataReaderDisposing(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("AvisosProgramados", StringComparison.Ordinal))
                LecturasDeAvisos++;
            // El catálogo también puede recibir Centros de origen que ya no están en la cartera.
            var esValoracion = command.CommandText.Contains("\"ContratosAcceso\"", StringComparison.Ordinal)
                && !command.CommandText.Contains("\"Centros\"", StringComparison.Ordinal);
            if (command.Parameters.Cast<DbParameter>().Any(p => p.Value is Guid id && id == centroId
                || esValoracion && p.Value is Guid[] ids && ids.Contains(centroId)))
            {
                Consultas++;
                if (fallar)
                    throw new InvalidOperationException("Fallo de lectura del Centro de Trabajo.");
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Una_subida_posterior_a_la_pasada_se_recupera_una_vez_al_dia_siguiente()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var dia = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Nuevo", PautaAvisoInbound.DocumentoNuevo(), dia, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddHours(1);
        await using (var datos = Contexto(_tceX.Id))
        {
            (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(dia);
            var e = await datos.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null);
            var ahora = _relojAvisos.Ahora.UtcDateTime;
            datos.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(
                new(e.ContratoAccesoId, Guid.NewGuid()), null, e.TipoDocumentoId, ahora));
            await datos.SaveChangesAsync();
        }

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        canal.Usuarios.Should().Equal(local);
        await using var lectura = Contexto(_tceX.Id);
        (await lectura.AvisosProgramados.SingleAsync()).DiaPrevisto.Should().Be(dia);
    }

    [Fact]
    public async Task El_bloqueo_temporal_no_excluye_al_programar_ni_al_entregar()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        (await datos.Users.SingleAsync(u => u.Id == local)).LockoutEnd = _relojAvisos.Ahora.AddMinutes(15);
        await datos.SaveChangesAsync();
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(local);
    }

    [Fact]
    public async Task El_correo_aceptado_se_reenvia_si_cambia_la_pauta_antes_de_confirmar()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        var primero = new CanalDePrueba(async _ =>
        {
            await using var escritura = Contexto(_tceX.Id, _usuarioX);
            var regla = await escritura.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie);
            regla.Editar(regla.Nombre, PautaAvisoInbound.Vencimiento(7, 2), DiaDeNegocio.Hoy(_relojAvisos));
            await escritura.SaveChangesAsync();
            return true;
        });

        (await EjecutarAvisosAsync(_tceX.Id, primero)).Entregados.Should().Be(0);
        primero.Canales.Should().Equal(CanalAvisoInbound.Correo);
        await using var lectura = Contexto(_tceX.Id);
        (await lectura.EntregasAvisoInbound.SingleAsync()).MotivoDescarte
            .Should().Be(MotivoDescarteAvisoInbound.RevisionCambiada);

        var segundo = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, segundo)).Entregados.Should().Be(1);
        (await EjecutarAvisosAsync(_tceX.Id, segundo)).Programados.Should().Be(0);
        segundo.Canales.Should().Equal(CanalAvisoInbound.Correo);
        segundo.Usuarios.Should().Equal(local);
    }

    [Fact]
    public async Task La_cancelacion_tras_aceptar_no_interrumpe_la_confirmacion()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        using var parada = new CancellationTokenSource();
        var canal = new CanalDePrueba(_ =>
        {
            parada.Cancel();
            return Task.FromResult(true);
        });

        (await EjecutarAvisosAsync(_tceX.Id, canal, ct: parada.Token)).Entregados.Should().Be(1);
        _relojAvisos.Plazos.Last().Plazo.Should().Be(TimeSpan.FromSeconds(30));
        await using var lectura = Contexto(_tceX.Id);
        (await lectura.EntregasAvisoInbound.SingleAsync()).Estado.Should().Be(EstadoEntregaAvisoInbound.Entregado);
    }

    [Fact]
    public async Task La_pauta_editada_hoy_no_regenera_el_aviso_pendiente_de_ayer()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var ayer = DiaDeNegocio.Hoy(_relojAvisos);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        var cerrado = new CanalDePrueba { AceptarCorreo = false };
        (await EjecutarAvisosAsync(_tceX.Id, cerrado)).Fallidos.Should().Be(1);

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var regla = await datos.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie);
        regla.Editar(regla.Nombre, PautaAvisoInbound.Vencimiento(7, 2), DiaDeNegocio.Hoy(_relojAvisos));
        await datos.SaveChangesAsync();

        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        canal.Canales.Should().BeEmpty();
        var anterior = await datos.AvisosProgramados.SingleAsync();
        anterior.DiaPrevisto.Should().Be(ayer);
        anterior.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.RevisionCambiada);

        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(1);
        (await datos.AvisosProgramados.AnyAsync(a => a.DiaPrevisto == ayer.AddDays(2))).Should().BeTrue();
    }

    [Fact]
    public async Task Al_caducar_la_reserva_se_reintenta_el_mismo_vencimiento_tras_la_medianoche()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var dia = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Hoy", PautaAvisoInbound.Vencimiento(0), dia, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla, diasParaVencer: 0);
        var cerrado = new CanalDePrueba(_ => Task.FromResult(false));
        (await EjecutarAvisosAsync(_tceX.Id, cerrado)).Fallidos.Should().Be(1);
        await using var lectura = Contexto(_tceX.Id);
        var id = (await lectura.AvisosProgramados.AsNoTracking().SingleAsync()).Id;
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(0);
        await EnvejecerReservaAsync(id);
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        var recuperado = await EjecutarAvisosAsync(_tceX.Id, canal);
        recuperado.Programados.Should().Be(0);
        recuperado.Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(local);
        var aviso = await lectura.AvisosProgramados.AsNoTracking().SingleAsync();
        aviso.Id.Should().Be(id);
        aviso.DiaPrevisto.Should().Be(dia);
        aviso.Intentos.Should().Be(2);
    }

    [Theory]
    [InlineData(true, "SinCorreoConfirmado")]
    [InlineData(false, "SinCartera")]
    public async Task El_aviso_sin_destinatarios_se_cierra_sin_reservar_y_cuenta_el_motivo(bool conCartera, string motivo)
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, conCartera ? [local] : []);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        (await datos.Users.SingleAsync(u => u.Id == local)).EmailConfirmed = false;
        datos.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Sin fecha",
            PautaAvisoInbound.PorEstado(1, EstadoParaAvisoInbound.PendienteDeSubir), DiaDeNegocio.Hoy(_relojAvisos), true));
        await datos.SaveChangesAsync();

        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        resultado.Exclusiones[motivo].Should().Be(1);
        resultado.Exclusiones["PendienteDeSubirSinFecha"].Should().Be(1);
        resultado.Descartados.Should().Be(1);
        var aviso = await datos.AvisosProgramados.Include(a => a.Entregas).SingleAsync();
        aviso.Entregas.Should().BeEmpty();
        aviso.Intentos.Should().Be(0);
        aviso.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        canal.Usuarios.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fallo_de_base_al_confirmar_no_detiene_al_otro_destinatario()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        var primero = true;
        var canal = new CanalDePrueba(async usuario =>
        {
            if (primero)
            {
                primero = false;
                await using var datos = Contexto(_tceX.Id);
                await datos.UserRoles.Where(r => r.UserId == usuario).ExecuteDeleteAsync();
            }
            return true;
        });
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        resultado.FallosPorTipo["PostgresException"].Should().Be(1);
        resultado.Entregados.Should().Be(1);
        canal.Usuarios.Should().HaveCount(2);
        await using var lectura = Contexto(_tceX.Id);
        (await lectura.EntregasAvisoInbound.SingleAsync(e => e.Estado == EstadoEntregaAvisoInbound.Entregado))
            .UsuarioId.Should().Be(canal.Usuarios[1]);
    }

    [Fact]
    public async Task El_fallo_de_un_alta_conserva_las_demas_y_no_adelanta_la_marca()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        datos.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Segunda", PautaAvisoInbound.Vencimiento(7),
            DiaDeNegocio.Hoy(_relojAvisos), true));
        await datos.SaveChangesAsync();

        var altas = 0;
        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, preparar: db =>
        {
            db.SavingChanges += (_, _) =>
            {
                if (db.ChangeTracker.Entries<AvisoProgramadoInbound>().Any(e => e.State == EntityState.Added) && ++altas == 2)
                    throw new DbUpdateException("Fallo de prueba.");
            };
        });
        resultado.FallosPorTipo[nameof(DbUpdateException)].Should().Be(1);
        resultado.Entregados.Should().Be(1);
        (await datos.GruposDestinoAvisoInbound.AsNoTracking().SingleAsync()).UltimaPasadaCompletada.Should().BeNull();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(1);
        (await datos.GruposDestinoAvisoInbound.AsNoTracking().SingleAsync()).UltimaPasadaCompletada.Should().Be(DiaDeNegocio.Hoy(_relojAvisos));
        canal.Usuarios.Should().Equal(local, local);
    }

    [Fact]
    public async Task Si_vence_el_plazo_de_programacion_la_entrega_tiene_su_propio_plazo()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, preparar: db =>
        {
            db.SavingChanges += (_, _) =>
            {
                if (db.ChangeTracker.Entries<GrupoDestinoAvisoInbound>().Any(e => e.State == EntityState.Modified))
                    _relojAvisos.Plazos.Single().Vencer();
            };
        });
        resultado.Fallidos.Should().Be(1);
        resultado.Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(local);
        await using var lectura = Contexto(_tceX.Id);
        (await lectura.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_cota_restante_o_el_apagado_no_reservan_el_siguiente_aviso_a_medias(bool apagar)
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos]);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        datos.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Segunda", PautaAvisoInbound.Vencimiento(7),
            DiaDeNegocio.Hoy(_relojAvisos), true));
        await datos.SaveChangesAsync();

        var canal = new CanalDePrueba();
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal, apagar ? 4 : 3,
            habilitado: () => !apagar || canal.Usuarios.Count < 2);
        resultado.Entregados.Should().Be(2);
        (await datos.AvisosProgramados.SingleAsync(a => a.Estado == EstadoEntregaAvisoInbound.Pendiente))
            .Intentos.Should().Be(0);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Con_otra_participacion_retirada_solo_se_atribuye_la_subida_con_fecha_original(bool conFecha)
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var dia = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Nuevo", PautaAvisoInbound.DocumentoNuevo(), dia, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        await using var datos = Contexto(_tceX.Id);
        var contrato = await datos.ContratosAcceso.Include(c => c.Participaciones).SingleAsync();
        var otra = new Empresa("Reformas", "B10380210");
        datos.Empresas.Add(otra);
        await datos.SaveChangesAsync();
        var participacion = contrato.AnadirParticipacion(otra.Id, dia.AddDays(-3));
        await datos.SaveChangesAsync();
        contrato.RetirarParticipacionPorId(participacion.Id, dia.AddDays(-1), _usuarioX, _relojAvisos.Ahora.UtcDateTime);
        var tipo = (await datos.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null)).TipoDocumentoId;
        datos.PendientesValidacionInbound.Add(PendienteValidacionInbound.Indexar(
            new(contrato.Id, Guid.NewGuid()), null, tipo, _relojAvisos.Ahora.UtcDateTime,
            conFecha ? _relojAvisos.Ahora.UtcDateTime : null));
        await datos.SaveChangesAsync();

        var resultado = await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba());
        resultado.Exclusiones.GetValueOrDefault("ParticipacionAmbigua").Should().Be(conFecha ? 0 : 1);
        resultado.Programados.Should().Be(conFecha ? 1 : 0);
    }

    [Fact]
    public async Task El_resumen_solo_incluye_carteras_con_hechos_visibles_y_revalida_cada_una()
    {
        var uno = await CrearGestorCaeAsync(_tceX.Id);
        var dos = await CrearGestorCaeAsync(_tceX.Id);
        var fuera = await CrearGestorCaeAsync(_tceX.Id);
        var dia = DiaDeNegocio.Hoy(_relojAvisos);
        var regla = ReglaAvisoTenantInbound.Propia("Resumen", PautaAvisoInbound.ResumenSemanal(dia.DayOfWeek), dia, true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [uno, dos], parcial: fuera, regla: regla);
        var canal = new CanalDePrueba(async primero =>
        {
            var otro = primero == uno ? dos : uno;
            await using var escritura = Contexto(_tceX.Id, _usuarioX);
            var cartera = await escritura.AsignacionesCartera.SingleAsync(c => c.UsuarioId == otro);
            cartera.Cerrar(MotivoCierreAsignacion.Revocada, _relojAvisos.Ahora.UtcDateTime);
            await escritura.SaveChangesAsync();
            return true;
        });
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        resultado.Entregados.Should().Be(1);
        resultado.Descartados.Should().Be(1);
        canal.Usuarios.Should().ContainSingle().Which.Should().NotBe(fuera);
        await using var lectura = Contexto(_tceX.Id);
        var aviso = await lectura.AvisosProgramados.Include(a => a.Entregas).SingleAsync();
        aviso.HechoId.Should().BeNull();
        aviso.Entregas.Select(e => e.UsuarioId).Should().BeEquivalentTo(new[] { uno, dos });
    }

    [Fact]
    public async Task Un_pendiente_vacio_se_descarta_sin_consumir_una_reserva()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        var grupo = new GrupoDestinoAvisoInbound();
        datos.GruposDestinoAvisoInbound.Add(grupo);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, await datos.ReglasAvisoInbound.SingleAsync(r => !r.DeSerie),
            Guid.NewGuid(), DiaDeNegocio.Hoy(_relojAvisos));
        datos.AvisosProgramados.Add(aviso);
        await datos.SaveChangesAsync();

        var resultado = await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba());
        resultado.Descartados.Should().Be(1);
        resultado.Entregados.Should().Be(1);
        await datos.Entry(aviso).ReloadAsync();
        aviso.Intentos.Should().Be(0);
        aviso.MotivoDescarte.Should().Be(MotivoDescarteAvisoInbound.SinDestinatarios);
    }

    [Fact]
    public async Task Sin_linea_Inbound_vigente_no_se_crean_reglas_ni_grupo()
    {
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba())).Fallidos.Should().Be(0);
        await using var datos = Contexto(_tceX.Id);
        (await datos.ReglasAvisoInbound.AnyAsync()).Should().BeFalse();
        (await datos.GruposDestinoAvisoInbound.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_alta_concurrente_respeta_el_interruptor_y_las_cinco_pautas_de_serie(bool pausarAntes)
    {
        _relojAvisos.Ahora = DateTimeOffset.UtcNow;
        var hoy = DiaDeNegocio.Hoy(_relojAvisos);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], sinReglas: true);
        await using var datos = Contexto(_tceX.Id, _usuarioX);
        await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba(), habilitado: () => false);
        (await datos.ReglasAvisoInbound.AnyAsync()).Should().BeFalse();
        (await datos.GruposDestinoAvisoInbound.AnyAsync()).Should().BeFalse();
        (await datos.AvisosProgramados.AnyAsync()).Should().BeFalse();

        var iniciales = ReglaAvisoTenantInbound.DeSerieIniciales(hoy);
        var siete = iniciales.Single(r => r.DiasUmbral == 7);
        if (pausarAntes)
        {
            siete.CambiarEstado(false, hoy);
            datos.Add(siete);
            await datos.SaveChangesAsync();
        }

        await Task.WhenAll(EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba()),
            EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba()));
        var filas = await datos.ReglasAvisoInbound.AsNoTracking().ToListAsync();
        filas.Should().HaveCount(5);
        // Las cinco filas C# deben pasar la lista cerrada del disparador PostgreSQL.
        foreach (var inicial in iniciales)
        {
            var fila = filas.Single(r => r.Nombre == inicial.Nombre);
            fila.Should().BeEquivalentTo(inicial, o => o.ComparingByMembers<ReglaAvisoTenantInbound>()
                .Excluding(r => r.Id).Excluding(r => r.TenantId));
            if (!inicial.Activa)
                fila.Id.Should().Be(inicial.Id);
        }
        var reglaId = filas.Single(r => r.DiasUmbral == 7).Id;
        (await datos.AvisosProgramados.CountAsync(a => a.ReglaId == reglaId)).Should().Be(pausarAntes ? 0 : 1);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(hoy);
        (await EjecutarAvisosAsync(_tceX.Id, new CanalDePrueba())).Programados.Should().Be(0);
    }

    [Fact]
    public async Task Una_primera_pasada_incompleta_recupera_la_ocurrencia_unica_al_cruzar_medianoche_de_Madrid()
    {
        _relojAvisos.Ahora = new DateTimeOffset(DiaDeNegocio.InicioEnUtc(Dia.AddDays(1))).AddMinutes(-1);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using var datos = Contexto(_tceX.Id);
        var fallo = new LecturasDelCentro(await datos.Centros.Select(c => c.Id).SingleAsync(), fallar: true);
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal, lector: fallo)).Fallidos.Should().BePositive();
        var grupo = await datos.GruposDestinoAvisoInbound.AsNoTracking().SingleAsync();
        grupo.PrimeraPasadaIntentada.Should().Be(Dia);
        grupo.UltimaPasadaCompletada.Should().BeNull();
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddMinutes(2);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Entregados.Should().Be(1);
        (await datos.AvisosProgramados.SingleAsync()).DiaPrevisto.Should().Be(Dia);
        (await datos.GruposDestinoAvisoInbound.SingleAsync()).UltimaPasadaCompletada.Should().Be(Dia.AddDays(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Solo_una_correspondencia_con_fecha_acreditada_programa_Documento_nuevo(bool auditarCambio)
    {
        _relojAvisos.Ahora = DateTimeOffset.UtcNow.AddDays(-2);
        var local = await CrearGestorCaeAsync(_tceX.Id);
        var regla = ReglaAvisoTenantInbound.Propia("Nuevo", PautaAvisoInbound.DocumentoNuevo(),
            DiaDeNegocio.Hoy(_relojAvisos), true);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local], regla: regla);
        await using var datos = Contexto(_tceX.Id, _usuarioX, actor: new ActorAvisos(ActorAuditoria.Normal(_usuarioX)));
        var evidencia = await datos.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null);
        var entrada = PendienteValidacionInbound.Indexar(new(evidencia.ContratoAccesoId, Guid.NewGuid()),
            null, null, _relojAvisos.Ahora.UtcDateTime);
        datos.Add(entrada);
        await datos.SaveChangesAsync();
        _relojAvisos.Ahora = _relojAvisos.Ahora.AddDays(1);
        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Exclusiones["DocumentoSinTipo"].Should().Be(1);
        await using var cambio = Contexto(_tceX.Id, _usuarioX,
            actor: auditarCambio ? new ActorAvisos(ActorAuditoria.Normal(_usuarioX)) : null);
        (await cambio.PendientesValidacionInbound.SingleAsync()).CorresponderTipo(evidencia.TipoDocumentoId);
        await cambio.SaveChangesAsync();
        _relojAvisos.Ahora = DateTimeOffset.UtcNow;
        var resultado = await EjecutarAvisosAsync(_tceX.Id, canal);
        if (auditarCambio)
        {
            resultado.Entregados.Should().Be(1);
            (await datos.AvisosProgramados.SingleAsync()).DiaPrevisto.Should().Be(DiaDeNegocio.Hoy(_relojAvisos));
        }
        else
        {
            resultado.Exclusiones["DocumentoSinFechaDeTipo"].Should().Be(1);
            resultado.Programados.Should().Be(0);
        }
    }

    private async Task<ResultadoAvisosInternosInbound> EjecutarAvisosAsync(Guid tenantId, CanalDePrueba canal,
        int limite = 50, CancellationToken ct = default, Func<bool>? habilitado = null, Action<CaeManagerDbContext>? preparar = null,
        DbCommandInterceptor? lector = null, EsperaCentrosAvisos? espera = null)
    {
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(tenantId);
        await using var servicios = new ServiceCollection().AddScoped(_ =>
        {
            var db = Contexto(tenantId, sistema: true, lector: lector);
            preparar?.Invoke(db);
            return db;
        }).BuildServiceProvider();
        var ejecutor = new EjecutorAvisosInternosInbound(servicios.GetRequiredService<IServiceScopeFactory>(), _relojAvisos, canal);
        return await ejecutor.EjecutarAsync(habilitado ?? (() => true), ct, limite, espera);
    }

    private sealed class CanalDePrueba(Func<Guid, Task<bool>>? aceptar = null) : ICanalAvisosInternosInbound
    {
        public bool AceptarCorreo { get; init; } = true;
        public List<Guid> Usuarios { get; } = [];
        public List<CanalAvisoInbound> Canales { get; } = [];
        public bool RecibioDireccion { get; private set; }

        public Task<bool> EntregarAsync(Guid entregaId, Guid usuarioId, CanalAvisoInbound canal, string? correo,
            CancellationToken cancellationToken)
        {
            Usuarios.Add(usuarioId);
            Canales.Add(canal);
            RecibioDireccion |= correo != null;
            if (canal == CanalAvisoInbound.Correo && !AceptarCorreo)
                return Task.FromResult(false);
            return aceptar?.Invoke(usuarioId) ?? Task.FromResult(true);
        }
    }

    private async Task PrepararEjecucionAsync(Guid tenantId, Guid usuarioId, Guid tenantTecId,
        Guid[] locales, Guid? parcial = null, Guid? externo = null, ReglaAvisoTenantInbound? regla = null, int diasParaVencer = 7,
        bool sinReglas = false, bool conHistorialC1 = true)
    {
        using var calendario = DiaDeNegocio.FijarRelojEnEsteFlujo(_relojAvisos);
        var ahora = _relojAvisos.Ahora.UtcDateTime;
        var hoy = DiaDeNegocio.De(ahora);
        await using var datos = Contexto(tenantId);
        var clienteEmpresarial = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        var otra = Empresa.CrearComoCliente("Otra empresa", "B10380194", false, null, null);
        var contratista = new Empresa("Montajes", "B10380202");
        var centro = new Centro(clienteEmpresarial.Id, clienteEmpresarial.Id, "Nave");
        var tipo = new TipoDocumento("Seguro", null, false, 0, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        var formacion = new TipoDocumento("Formación", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        datos.Empresas.AddRange(clienteEmpresarial, otra, contratista);
        datos.Centros.Add(centro);
        datos.TiposDocumento.AddRange(tipo, formacion);
        datos.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPrueba",
            TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-1), ahora));
        await datos.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        plantilla.AnadirRequisito(tipo, null, atributos);
        plantilla.AnadirRequisito(formacion, null, atributos);
        datos.PlantillasRequisitos.Add(plantilla);
        var contrato = ContratoAcceso.Crear(clienteEmpresarial.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, null);
        contrato.VincularTenantContratista(tenantTecId);
        datos.ContratosAcceso.Add(contrato);
        var configuracion = ConfiguracionInboundTenant.PorOmision();
        if (conHistorialC1)
            configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, usuarioId, ahora.AddMonths(-3));
        else
        {
            // Fila anterior al historial. Se reproducen sus valores sin fabricar una fecha de activación.
            datos.Entry(configuracion).Property(c => c.NumeroVersion).CurrentValue = 1;
            datos.Entry(configuracion).Property(c => c.ModoDocumentoCaducado).CurrentValue = ModoCadena.Activa;
        }
        datos.ConfiguracionesInboundTenant.Add(configuracion);

        var desde = ahora.AddDays(-1);
        AsignacionOperacion Interna(Guid clienteEmpresarialId) => AsignacionOperacion.Interna(tenantId,
            ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteEmpresarialId), desde, null, ahora);
        var propia = Interna(clienteEmpresarial.Id);
        datos.AsignacionesOperacion.Add(propia);
        foreach (var id in locales)
            datos.AsignacionesCartera.Add(AsignacionCartera.Interna(propia, id, AmbitoAsignacion.Universal, desde, null, ahora));
        if (parcial is { } fuera)
        {
            var acotada = Interna(otra.Id);
            datos.AsignacionesOperacion.Add(acotada);
            datos.AsignacionesCartera.Add(AsignacionCartera.Interna(acotada, fuera, AmbitoAsignacion.Universal, desde, null, ahora));
        }
        if (externo is { } delegado)
        {
            var operacion = AsignacionOperacion.Externa(tenantId, tenantTecId, ServicioCae.Outbound,
                AmbitoAsignacion.Universal, desde, null, ahora);
            OperacionExternaAmparada.Agregar(datos, operacion);
            datos.AsignacionesCartera.Add(AsignacionCartera.Externa(operacion, delegado, Roles.GestorCae,
                AmbitoAsignacion.Universal, desde, null, ahora));
        }
        await datos.SaveChangesAsync();
        datos.EvidenciasInbound.Add(EvidenciaParaAviso(contrato.Id, tenantTecId, tipo.Id, usuarioId, hoy.AddDays(diasParaVencer)));
        datos.EvidenciasInbound.Add(EvidenciaParaAviso(contrato.Id, tenantTecId, formacion.Id, usuarioId, hoy.AddDays(7), Guid.NewGuid()));
        await datos.SaveChangesAsync();

        if (sinReglas)
            return;

        // Estas pruebas aíslan una pauta propia. Las de alta automática parten del Tenant sin filas.
        await using var escritura = Contexto(tenantId, usuarioId);
        foreach (var inicial in ReglaAvisoTenantInbound.DeSerieIniciales(hoy))
        {
            inicial.CambiarEstado(false, hoy);
            escritura.ReglasAvisoInbound.Add(inicial);
        }
        escritura.ReglasAvisoInbound.Add(regla ?? ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), hoy, true));
        await escritura.SaveChangesAsync();
    }

    private EvidenciaInbound EvidenciaParaAviso(Guid contratoId, Guid origen, Guid tipoId, Guid usuarioId, DateOnly vence,
        Guid? trabajadorId = null) =>
        EvidenciaInbound.Registrar(new(contratoId, origen, Guid.NewGuid(), Guid.NewGuid()), tipoId,
            new(trabajadorId, "Sujeto de prueba", trabajadorId is null ? null : "12345678Z"),
            DiaDeNegocio.Hoy(_relojAvisos).AddMonths(-1), vence, false, null,
            new($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), usuarioId, _relojAvisos.Ahora.UtcDateTime);
}
