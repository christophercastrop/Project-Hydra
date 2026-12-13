using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Caducidades;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Caducidades;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Configuracion;

public partial class ConfiguracionInboundTenantBajoRuntimeTests
{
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
        resultado.Should().Be(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
        canal.Usuarios.Should().Equal(local);
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Programados.Should().Be(0);
        (await EjecutarAvisosAsync(_tceY.Id, canal)).Entregados.Should().Be(1);
        canal.Usuarios.Should().Equal(local, externo);
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        (await lectura.EntregasAvisoInbound.SingleAsync()).UsuarioId.Should().Be(local);
        (await lectura.ReglasAvisoInbound.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData("cartera")]
    [InlineData("bloqueo")]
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
                    cartera.Cerrar(MotivoCierreAsignacion.Revocada, DateTime.UtcNow);
                    break;
                case "bloqueo":
                    (await escritura.Users.SingleAsync(u => u.Id == otro)).LockoutEnd = DateTimeOffset.UtcNow.AddMinutes(15);
                    break;
                case "correo":
                    (await escritura.Users.SingleAsync(u => u.Id == otro)).EmailConfirmed = false;
                    break;
                case "renovacion":
                    var evidencia = await escritura.EvidenciasInbound.SingleAsync(e => e.TrabajadorOrigenId == null);
                    escritura.EvidenciasInbound.Add(EvidenciaParaAviso(evidencia.ContratoAccesoId,
                        evidencia.TenantOrigenId, evidencia.TipoDocumentoId, _usuarioX, DiaDeNegocio.Hoy().AddDays(90)));
                    break;
                case "revision":
                    (await escritura.ReglasAvisoInbound.SingleAsync()).CambiarEstado(false, DiaDeNegocio.Hoy());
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
            (await escritura.ReglasAvisoInbound.SingleAsync()).EditarMensaje(true, true, "Aviso", "Revisa los requisitos.");
            await escritura.SaveChangesAsync();
        }

        var canal = new CanalDePrueba();
        (await EjecutarAvisosAsync(_tceX.Id, canal)).Should().Be(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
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
        resultado.Should().Be(new ResultadoAvisosInternosInbound(1, 1, 0, 1));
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
        (await EjecutarAvisosAsync(_tceX.Id, canal, 1)).Should().Be(new ResultadoAvisosInternosInbound(1, 0, 0, 1));
        canal.Usuarios.Should().ContainSingle();
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(_tceX.Id);
        await using var lectura = Contexto(_tceX.Id, sistema: true);
        (await lectura.EntregasAvisoInbound.CountAsync(e => e.Estado == EstadoEntregaAvisoInbound.Pendiente)).Should().Be(2);
    }

    [Fact]
    public async Task La_cota_limita_las_altas_y_los_intentos_y_la_siguiente_pasada_continua_sin_duplicar()
    {
        var local = await CrearGestorCaeAsync(_tceX.Id);
        await PrepararEjecucionAsync(_tceX.Id, _usuarioX, _tceY.Id, [local]);
        await using (var escritura = Contexto(_tceX.Id, _usuarioX))
        {
            escritura.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Segunda", PautaAvisoInbound.Vencimiento(7),
                DiaDeNegocio.Hoy(), true));
            await escritura.SaveChangesAsync();
        }

        var canal = new CanalDePrueba();
        for (var i = 0; i < 2; i++)
            (await EjecutarAvisosAsync(_tceX.Id, canal, 1)).Should().Be(new ResultadoAvisosInternosInbound(1, 1, 0, 0));
        (await EjecutarAvisosAsync(_tceX.Id, canal, 1)).Should().Be(new ResultadoAvisosInternosInbound(0, 0, 0, 0));
        canal.Usuarios.Should().Equal(local, local);
    }

    private async Task<ResultadoAvisosInternosInbound> EjecutarAvisosAsync(Guid tenantId, CanalDePrueba canal, int limite = 50)
    {
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        using var tenant = AmbitoTenantExplicito.Establecer(tenantId);
        await using var servicios = new ServiceCollection().AddScoped(_ => Contexto(tenantId, sistema: true)).BuildServiceProvider();
        var ejecutor = new EjecutorAvisosInternosInbound(servicios.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, canal);
        return await ejecutor.EjecutarAsync(() => true, CancellationToken.None, limite);
    }

    private sealed class CanalDePrueba(Func<Guid, Task<bool>>? aceptar = null) : ICanalAvisosInternosInbound
    {
        public List<Guid> Usuarios { get; } = [];
        public List<CanalAvisoInbound> Canales { get; } = [];
        public bool RecibioDireccion { get; private set; }

        public Task<bool> EntregarAsync(Guid entregaId, Guid usuarioId, CanalAvisoInbound canal, string? correo,
            CancellationToken cancellationToken)
        {
            Usuarios.Add(usuarioId);
            Canales.Add(canal);
            RecibioDireccion |= correo != null;
            return aceptar?.Invoke(usuarioId) ?? Task.FromResult(true);
        }
    }

    private async Task PrepararEjecucionAsync(Guid tenantId, Guid usuarioId, Guid tenantTecId,
        Guid[] locales, Guid? parcial = null, Guid? externo = null)
    {
        var ahora = DateTime.UtcNow;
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
        configuracion.CambiarModo(CadenaInbound.DocumentoCaducado, ModoCadena.Activa, usuarioId, ahora);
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
        datos.EvidenciasInbound.Add(EvidenciaParaAviso(contrato.Id, tenantTecId, tipo.Id, usuarioId, hoy.AddDays(7)));
        datos.EvidenciasInbound.Add(EvidenciaParaAviso(contrato.Id, tenantTecId, formacion.Id, usuarioId, hoy.AddDays(7), Guid.NewGuid()));
        await datos.SaveChangesAsync();

        await using var escritura = Contexto(tenantId, usuarioId);
        escritura.ReglasAvisoInbound.Add(ReglaAvisoTenantInbound.Propia("Vence", PautaAvisoInbound.Vencimiento(7), hoy, true));
        await escritura.SaveChangesAsync();
    }

    private static EvidenciaInbound EvidenciaParaAviso(Guid contratoId, Guid origen, Guid tipoId, Guid usuarioId, DateOnly vence,
        Guid? trabajadorId = null) =>
        EvidenciaInbound.Registrar(new(contratoId, origen, Guid.NewGuid(), Guid.NewGuid()), tipoId,
            new(trabajadorId, "Sujeto de prueba", trabajadorId is null ? null : "12345678Z"),
            DiaDeNegocio.Hoy().AddMonths(-1), vence, false, null,
            new($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), usuarioId, DateTime.UtcNow);
}
