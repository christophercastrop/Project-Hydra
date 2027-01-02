using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Configuracion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Operaciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Inbound.Validacion;
using CaeManager.Infrastructure.Persistence.ContextoRls;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

/// <summary>
/// <see cref="AplicacionDecisionesInboundHostedService"/> con la composición de la aplicación: usuario, alcance, autorización,
/// comportamientos de MediatR, interceptores y almacén de producción, bajo <c>cae_app_runtime</c> y RLS. Nadie tiene la
/// validación abierta: no hay petición ni circuito.
/// </summary>
public partial class EvidenciasInboundBajoRuntimeTests
{
    [Fact]
    public async Task El_servidor_descarta_el_veredicto_si_la_plantilla_del_centro_empezo_a_pedir_un_especifico_en_la_ventana()
    {
        await DarCarteraAsync();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();

        await using (var cambio = Contexto(_lector.Id, _usuarioLector))
        {
            var tipo = await cambio.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            await PedidosDelCentroDePrueba.RetirarAsync(cambio, _contrato.CentroId);
            var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
            var requisito = plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
            cambio.PlantillasRequisitos.Add(plantilla);
            await cambio.SaveChangesAsync();
            requisito.CreadoEnUtc.Should().BeAfter(reloj.AhoraUtc).And.BeBefore(reloj.AhoraUtc + VeredictoInbound.VentanaDeshacer);
        }

        await reloj.AvanzarAsync(PlazoDelServidor);
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = Contexto(_lector.Id, _usuarioLector);
        (await lectura.EvidenciasInbound.AnyAsync(e => e.DocumentoOrigenId == _formacion)).Should().BeFalse();
        var cola = new ObtenerColaValidacionInboundQueryHandler(lectura, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(lectura),
            lectura, lectura, lectura, lectura, lectura, new AutorizacionInboundQuePermite(), lectura);
        (await cola.Handle(new(), CancellationToken.None)).Should().ContainSingle(d =>
            d.ContratoAccesoId == _contrato.Id && d.DocumentoOrigenId == _formacion)
            .Which.ValidacionDescartada.Should().BeTrue();
    }

    private static readonly TimeSpan PlazoDelServidor =
        VeredictoInbound.VentanaDeshacer + AplicacionDecisionesInboundHostedService.Margen + TimeSpan.FromSeconds(1);

    [Fact]
    public async Task El_servidor_aplica_la_decision_vencida_con_la_autoridad_de_quien_la_tomo_y_la_audita_como_Sistema()
    {
        await DarCarteraAsync();
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance()).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await using var aplicacion = AplicacionSinSesion(TimeProvider.System);
        using var servicio = Servicio(aplicacion);
        var accesosAntes = (await AccesosEnElTenantPropietarioAsync()).Count(a => a.UsuarioId == _usuarioLector);

        await servicio.ProcesarAsync(CancellationToken.None);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana, "el plazo de Deshacer sigue abierto");

        // El disparador contrasta el alta de la evidencia con el reloj de la base.
        await Task.Delay(PlazoDelServidor);
        await servicio.ProcesarAsync(CancellationToken.None);
        await servicio.ProcesarAsync(CancellationToken.None);

        var decision = await DecisionAsync(alta.Valor);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        var evidencia = await lectura.EvidenciasInbound.SingleAsync(e => e.DocumentoOrigenId == _formacion);
        (evidencia.Id, evidencia.Estado).Should().Be((decision.EvidenciaId!.Value, EstadoEvidenciaInbound.Aceptada));
        var auditoria = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == evidencia.Id);
        (auditoria.TipoActor, auditoria.ActorRealUsuarioId).Should().Be((TipoActorAuditoria.Sistema, (Guid?)_usuarioLector));
        (await AccesosEnElTenantPropietarioAsync()).Count(a => a.UsuarioId == _usuarioLector).Should().BeGreaterThan(accesosAntes,
            "la lectura del original queda a nombre de quien decidió");
    }

    /// <summary>
    /// Lo que cambió entre decidir y aplicar se comprueba al aplicar. «Sin cambios» es el control: los mismos pasos y el mismo
    /// reloj, y se aplica.
    /// </summary>
    [Theory]
    [InlineData("sin cambios", true)]
    [InlineData("sin cartera", false)]
    [InlineData("cuenta desactivada", false)]
    [InlineData("sello cambiado", false)]
    [InlineData("rol de solo lectura", false)]
    [InlineData("lectura revocada", false)]
    [InlineData("lectura revocada, un día después", false)]
    [InlineData("rechazo", false)]
    public async Task El_servidor_solo_aplica_lo_que_quien_decidio_todavia_podria_aplicar(string caso, bool seAplica)
    {
        if (caso != "sin cartera")
            await DarCarteraAsync();
        // Un día después, lo que ya no se lista se cierra. Sin autorización tampoco se lista, pero puede volver: no se cierra.
        var espera = PlazoDelServidor
            + (caso == "lectura revocada, un día después" ? RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal : TimeSpan.Zero);
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-espera);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal,
            caso == "rechazo" ? new RechazoInicialEvidenciaInbound(CausaRechazoEvidenciaInbound.Ilegible, "No se lee.") : null)
        { IdentidadVista = new("12345678Z"), Visualizacion = caso == "rechazo" ? null : new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var cambio = Contexto(_lector.Id))
        {
            if (caso == "cuenta desactivada")
            {
                var cuenta = await cambio.Users.SingleAsync(u => u.Id == _usuarioLector);
                cuenta.Desactivar();
                // Con su sello de antes, para que lo que se mida sea la desactivación y no el cambio de sello.
                cuenta.SecurityStamp = SelloDe(_usuarioLector);
            }
            if (caso == "sello cambiado")
                (await cambio.Users.SingleAsync(u => u.Id == _usuarioLector)).SecurityStamp = Guid.NewGuid().ToString();
            if (caso == "rol de solo lectura")
            {
                cambio.UserRoles.RemoveRange(await cambio.UserRoles.Where(r => r.UserId == _usuarioLector).ToListAsync());
                cambio.UserRoles.Add(new() { UserId = _usuarioLector, RoleId = await cambio.Roles.Where(r => r.Name == "Consulta").Select(r => r.Id).SingleAsync() });
            }
            await cambio.SaveChangesAsync();
        }
        if (caso.StartsWith("lectura revocada", StringComparison.Ordinal))
        {
            await using var propietario = Contexto(_contratista.Id, _usuarioContratista);
            (await propietario.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioContratista, DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        }
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);

        await servicio.ProcesarAsync(CancellationToken.None);

        var decision = await DecisionAsync(alta.Valor);
        decision.Estado.Should().Be(seAplica ? EstadoVeredictoInbound.Materializado : EstadoVeredictoInbound.EnVentana);
        decision.OriginalFaltaDesdeUtc.Should().BeNull("sin autorización o sin poder leer no se anota que el original falte");
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().Be(seAplica);
    }

    [Fact]
    public async Task El_servidor_y_la_pantalla_a_la_vez_dejan_una_sola_evidencia()
    {
        await DarCarteraAsync();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-PlazoDelServidor);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(PlazoDelServidor);
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        var pausa = new PausaAntesDelCommit();
        await using var pantalla = Contexto(_lector.Id, _usuarioLector, extra: pausa);

        var desdeLaPantalla = CrearMaterializacion(pantalla, pantalla, reloj)
            .Handle(new MaterializarVeredictosInboundCommand(alta.Valor), CancellationToken.None);
        Task? desdeElServidor = null;
        try
        {
            await Task.WhenAny(desdeLaPantalla, pausa.Alcanzada.Task).WaitAsync(TimeSpan.FromSeconds(30));
            desdeLaPantalla.IsCompleted.Should().BeFalse("la pantalla se queda antes de confirmar");
            var pid = await pausa.Alcanzada.Task;
            desdeElServidor = servicio.ProcesarAsync(CancellationToken.None);
            (await EsperaAlBloqueanteAsync(pid)).Should().BeTrue("el servidor toma la misma decisión mientras la pantalla no ha confirmado");
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await ((Task)desdeLaPantalla).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (desdeElServidor is not null)
                await desdeElServidor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        (await desdeLaPantalla).Valor.Should().Be(1);
        var decision = await DecisionAsync(alta.Valor);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
    }

    /// <summary>
    /// Renovado o retirado de verdad por el Tenant de la Empresa contratista, con el listado de la base. El día se cuenta desde la
    /// primera vez que falta, no desde que se decidió.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_servidor_cierra_la_decision_cuyo_original_lleva_un_dia_renovado_o_retirado(bool renovado)
    {
        await DarCarteraAsync();
        // En el primer intento la decisión ya tiene más de un día; tras la segunda espera el reloj vuelve a la hora real.
        var espera = RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal + PlazoDelServidor;
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-(espera + RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal));
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var original = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
            if (renovado)
            {
                var nuevo = Documento.DeTrabajador(_ana, original.TipoDocumentoId, _hoy, VigenciaDocumento.VenceEl(_hoy.AddYears(2)),
                    $"{_contratista.Id:N}/{Guid.NewGuid():N}.pdf");
                tec.Documentos.Add(nuevo);
                await tec.SaveChangesAsync();
                original.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            }
            else
                original.MarcarComoEliminado(_usuarioContratista);
            await tec.SaveChangesAsync();
        }
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);

        await servicio.ProcesarAsync(CancellationToken.None);

        var primera = await DecisionAsync(alta.Valor);
        (primera.Estado, primera.OriginalFaltaDesdeUtc).Should().Be((EstadoVeredictoInbound.EnVentana, (DateTime?)reloj.AhoraUtc),
            "la primera ausencia solo se anota, aunque la decisión tenga más de un día");

        // El servicio necesita la decisión todavía en ventana para descartarla. El registro directo solo comunica el error.
        var plazo = RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal;
        plazo.Should().Be(TimeSpan.FromHours(24));
        await reloj.AvanzarAsync(plazo - TimeSpan.FromSeconds(1));
        await using (var directo = AbrirContexto())
            (await CrearRegistro(directo, directo, reloj: reloj).Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion),
                VeredictoId: alta.Valor), CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);

        await reloj.AvanzarAsync(TimeSpan.FromSeconds(1));
        await using (var directo = AbrirContexto())
            (await CrearRegistro(directo, directo, reloj: reloj).Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null, Vistas(_formacion),
                VeredictoId: alta.Valor), CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.OriginalRetirado);

        await servicio.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse("la decisión no pasa nunca al Documento nuevo");
    }

    /// <summary>
    /// Parada ordenada con la copia ya hecha y antes de confirmar: el código sigue corriendo, borra la copia y el reintento
    /// deja una.
    /// </summary>
    [Fact]
    public async Task Una_parada_antes_de_confirmar_deja_la_decision_en_ventana_y_se_aplica_despues()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var parada = new CancellationTokenSource();
        await using var cerrojo = await BloquearDecisionAsync(alta);

        using (var cortado = Servicio(aplicacion))
        {
            var aplicando = cortado.ProcesarAsync(parada.Token);
            (await EsperaAlBloqueanteAsync(cerrojo.ProcessID, aplicando)).Should().BeTrue("la copia va antes de bloquear la decisión");
            CopiasDelTenantPropietario().Should().HaveCount(1);
            await parada.CancelAsync();
            await FluentActions.Awaiting(() => aplicando).Should().ThrowAsync<OperationCanceledException>();
        }

        await cerrojo.CloseAsync();
        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        CopiasDelTenantPropietario().Should().BeEmpty();
        using var siguiente = Servicio(aplicacion);

        await siguiente.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        CopiasDelTenantPropietario().Should().HaveCount(1);
    }

    /// <summary>
    /// Un proceso que muere con la copia hecha y sin confirmar no ejecuta la limpieza: ese archivo queda sin evidencia y el
    /// reintento hace otro. Se mide el huérfano que hoy nada recoge.
    /// </summary>
    [Fact]
    public async Task Si_el_proceso_muere_antes_de_confirmar_queda_una_copia_sin_evidencia_y_el_reintento_deja_una_evidencia()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        string huerfana;
        byte[] contenido;
        await using (var aplicacion = AplicacionSinSesion(reloj))
        {
            using var parada = new CancellationTokenSource();
            await using var cerrojo = await BloquearDecisionAsync(alta);
            using var cortado = Servicio(aplicacion);
            var aplicando = cortado.ProcesarAsync(parada.Token);
            (await EsperaAlBloqueanteAsync(cerrojo.ProcessID, aplicando)).Should().BeTrue();
            huerfana = CopiasDelTenantPropietario().Single();
            contenido = await File.ReadAllBytesAsync(huerfana);
            await parada.CancelAsync();
            await FluentActions.Awaiting(() => aplicando).Should().ThrowAsync<OperationCanceledException>();
        }
        // La parada del test sí deja correr la limpieza: se repone lo que había en disco en el instante del corte.
        await File.WriteAllBytesAsync(huerfana, contenido);
        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);

        await using var reiniciada = AplicacionSinSesion(reloj);
        using var servicio = Servicio(reiniciada);
        await servicio.ProcesarAsync(CancellationToken.None);

        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        var evidencia = await lectura.EvidenciasInbound.SingleAsync();
        var copias = CopiasDelTenantPropietario();
        copias.Should().HaveCount(2);
        copias.Where(c => Path.GetFileName(c) != Path.GetFileName(evidencia.ArchivoUrl)).Should().ContainSingle()
            .Which.Should().Be(huerfana);
    }

    /// <summary>
    /// Otro contexto ve el original y borra la marca entre la comprobación de quien lo da por retirado y su guardado.
    /// </summary>
    [Fact]
    public async Task Si_otro_contexto_borra_la_marca_mientras_se_descarta_el_original_retirado_la_decision_sigue_en_ventana()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.Documentos.SingleAsync(d => d.Id == _formacion)).MarcarComoEliminado(_usuarioContratista);
            await tec.SaveChangesAsync();
        }
        await using (var primera = AbrirContexto())
            await CrearMaterializacion(primera, primera, reloj).Handle(new MaterializarVeredictosInboundCommand(alta), CancellationToken.None);
        (await DecisionAsync(alta)).OriginalFaltaDesdeUtc.Should().NotBeNull();
        await reloj.AvanzarAsync(RegistrarEvidenciaInboundCommandHandler.PlazoSinOriginal);

        await using var cola = AbrirContexto();
        await using var otro = AbrirContexto();
        var guardados = 0;
        var unidad = new UnidadDeTrabajoDePrueba(async ct =>
        {
            guardados++;
            var actual = await otro.VeredictosInbound.SingleAsync(v => v.Id == alta, ct);
            actual.AnotarOriginalPresente();
            await otro.SaveChangesAsync(ct);
            return await cola.SaveChangesAsync(ct);
        });
        var resultado = await CrearMaterializacion(cola, unidad, reloj)
            .Handle(new MaterializarVeredictosInboundCommand(alta), CancellationToken.None);

        guardados.Should().Be(1, "el descarte llegó a intentarse");
        resultado.Valor.Should().Be(0);
        cola.ChangeTracker.HasChanges().Should().BeFalse();
        var decision = await DecisionAsync(alta);
        (decision.Estado, decision.OriginalFaltaDesdeUtc).Should().Be((EstadoVeredictoInbound.EnVentana, (DateTime?)null));
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
    }

    /// <summary>
    /// El primer contexto lista sin el original; antes de que anote la ausencia, otro lo ve y no puede abrirlo. Como no había
    /// marca, el segundo no escribe nada: la del primero no puede quedar.
    /// </summary>
    [Fact]
    public async Task Si_otro_contexto_ve_el_original_antes_de_que_se_anote_su_ausencia_la_marca_no_queda()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var cola = AbrirContexto();
        await using var otro = AbrirContexto();
        var segundo = CrearMaterializacion(otro, otro, reloj, lector: new LectorIntervenido(new LectorDocumentosInboundEnBase(otro))
        {
            AlAbrir = () => throw new IOException("lectura interrumpida"),
        });
        var listados = 0;
        var primero = CrearMaterializacion(cola, cola, reloj, lector: new LectorIntervenido(new LectorDocumentosInboundEnBase(cola))
        {
            Listar = async listado =>
            {
                if (++listados > 1)
                    return listado;
                Func<Task> intento = () => segundo.Handle(new MaterializarVeredictosInboundCommand(alta), CancellationToken.None);
                await intento.Should().ThrowAsync<IOException>();
                return [];
            },
        });

        var resultado = await primero.Handle(new MaterializarVeredictosInboundCommand(alta), CancellationToken.None);

        listados.Should().Be(2, "se anota y se vuelve a listar");
        resultado.Valor.Should().Be(0);
        var decision = await DecisionAsync(alta);
        (decision.Estado, decision.OriginalFaltaDesdeUtc).Should().Be((EstadoVeredictoInbound.EnVentana, (DateTime?)null));
    }

    [Fact]
    public async Task Ver_el_original_reinicia_el_plazo_aunque_otra_via_confirme_la_ausencia_justo_antes_del_guardado()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var primero = AbrirContexto();
        var propuesta = await primero.VeredictosInbound.SingleAsync(v => v.Id == alta);
        propuesta.ProponerOriginalAusente(reloj.AhoraUtc);
        await primero.SaveChangesAsync();

        await using var segundo = AbrirContexto();
        var intentos = 0;
        var unidad = new UnidadDeTrabajoDePrueba(async ct =>
        {
            if (++intentos == 1)
            {
                propuesta.AnotarOriginalAusente(reloj.AhoraUtc);
                await primero.SaveChangesAsync(ct);
            }
            return await segundo.SaveChangesAsync(ct);
        });
        var lector = new LectorIntervenido(new LectorDocumentosInboundEnBase(segundo))
        {
            AlAbrir = () => throw new IOException("lectura interrumpida"),
        };
        var registro = CrearRegistro(segundo, unidad, reloj: reloj, lector: lector);
        Func<Task> intento = () => registro.Handle(new(_contrato.Id, _formacion, _tipoFormacionX, null,
            Vistas(_formacion), VeredictoId: alta), CancellationToken.None);
        await intento.Should().ThrowAsync<IOException>();

        var decision = await DecisionAsync(alta);
        decision.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        decision.OriginalFaltaDesdeUtc.Should().BeNull("el original se listó aunque no se pudiera abrir");
        intentos.Should().Be(2, "la confirmación concurrente cambió la marca del primer intento");
    }

    private sealed class LectorIntervenido(ILectorDocumentosInbound real) : ILectorDocumentosInbound
    {
        public Func<IReadOnlyList<DocumentoInboundDto>, Task<IReadOnlyList<DocumentoInboundDto>>>? Listar { get; init; }
        public Action? AlAbrir { get; init; }

        public Task<AutorizacionInboundDto?> AutorizacionDelContratoAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default) =>
            real.AutorizacionDelContratoAsync(contratoAccesoId, cancellationToken);

        public async Task<IReadOnlyList<DocumentoInboundDto>> DocumentosAutorizadosAsync(Guid contratoAccesoId, CancellationToken cancellationToken = default)
        {
            var listado = await real.DocumentosAutorizadosAsync(contratoAccesoId, cancellationToken);
            return Listar is null ? listado : await Listar(listado);
        }

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentoInboundDto>>> DocumentosAutorizadosAsync(
            IReadOnlyCollection<Guid> contratoAccesoIds, CancellationToken cancellationToken = default) =>
            real.DocumentosAutorizadosAsync(contratoAccesoIds, cancellationToken);

        public Task<ArchivoInboundDto?> ArchivoAutorizadoAsync(Guid contratoAccesoId, Guid documentoId, CancellationToken cancellationToken = default)
        {
            AlAbrir?.Invoke();
            return real.ArchivoAutorizadoAsync(contratoAccesoId, documentoId, cancellationToken);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tras_apagar_con_una_validacion_pendiente_la_cola_o_el_servidor_al_reactivar_la_aplican_una_vez(bool abrirCola)
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        var configuracion = aplicacion.GetRequiredService<IConfiguration>();
        configuracion[AplicacionDecisionesEnServidor.Clave] = "false";
        await servicio.ProcesarAsync(default);
        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        CopiasDelTenantPropietario().Should().BeEmpty();

        if (abrirCola)
        {
            await using var pantalla = AbrirContexto();
            var cola = CrearMaterializacion(pantalla, pantalla, reloj);
            (await cola.Handle(new MaterializarVeredictosInboundCommand(), default)).Valor.Should().Be(1);
        }

        configuracion[AplicacionDecisionesEnServidor.Clave] = "true";
        await servicio.ProcesarAsync(default);
        await servicio.ProcesarAsync(default);
        var decision = await DecisionAsync(alta);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
        CopiasDelTenantPropietario().Should().HaveCount(1);
    }

    [Fact]
    public async Task El_servidor_no_acredita_el_numero_de_identidad_corregido_con_una_decision_anterior()
    {
        await using (var tce = AbrirContexto())
        {
            var ajuste = ConfiguracionInboundTenant.PorOmision();
            ajuste.CambiarRevalidacionIdentidad(_cliente, true, _usuarioLector, DateTime.UtcNow);
            tce.ConfiguracionesInboundTenant.Add(ajuste);
            await tce.SaveChangesAsync();
        }
        var (alta, reloj) = await DecisionVencidaAsync();
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            var persona = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
            persona.CorregirDocumentoIdentidad("X1234567L");
            await tec.SaveChangesAsync();
        }

        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        await servicio.ProcesarAsync(default);
        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = AbrirContexto();
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        CopiasDelTenantPropietario().Should().BeEmpty();
        var cola = new ObtenerColaValidacionInboundQueryHandler(lectura, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(lectura),
            lectura, lectura, lectura, lectura, lectura, new AutorizacionInboundQuePermite(), lectura);
        (await cola.Handle(new(), default)).Select(p => p.DocumentoOrigenId).Should().Contain(_formacion);
    }

    [Fact]
    public async Task La_ranura_entrante_solo_aplica_cuando_Postgres_le_entrega_el_liderazgo()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var saliente = AplicacionSinSesion(reloj);
        await using var entrante = AplicacionSinSesion(reloj);
        var anterior = saliente.GetRequiredService<IEleccionLiderService>();
        var observador = new EleccionObservada(entrante.GetRequiredService<IEleccionLiderService>());
        using var servicio = ActivatorUtilities.CreateInstance<AplicacionDecisionesInboundHostedService>(entrante, observador);
        const string clave = AplicacionDecisionesInboundHostedService.ClaveDeLider;

        // El propio servicio debe pedir el liderazgo en cada ciclo, también tras perder el primero.
        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var adquirido = await anterior.IntentarEjecutarComoLiderAsync(clave, async ct =>
            {
                await servicio.StartAsync(ct);
                (await observador.PrimerIntento.Task.WaitAsync(ct)).Should().Be((clave, false));
                (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
                CopiasDelTenantPropietario().Should().BeEmpty();
            }, plazo.Token);
            adquirido.Should().BeTrue();
            (await observador.CicloComoLider.Task.WaitAsync(plazo.Token)).Should().Be(clave);
        }
        finally
        {
            await servicio.StopAsync(CancellationToken.None);
        }

        var decision = await DecisionAsync(alta);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
        CopiasDelTenantPropietario().Should().HaveCount(1);
    }

    private sealed class EleccionObservada(IEleccionLiderService real) : IEleccionLiderService
    {
        public TaskCompletionSource<(string Clave, bool Adquirido)> PrimerIntento { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> CicloComoLider { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            var adquirido = await real.IntentarEjecutarComoLiderAsync(clave, trabajo, cancellationToken);
            PrimerIntento.TrySetResult((clave, adquirido));
            if (adquirido)
                CicloComoLider.TrySetResult(clave);
            return adquirido;
        }
    }

    [Fact]
    public async Task Al_perder_la_lectura_entre_la_copia_y_la_confirmacion_no_se_aplica_ni_se_descarta()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var aplicacion = AplicacionSinSesion(reloj);
        using var servicio = Servicio(aplicacion);
        await using var cerrojo = await BloquearDecisionAsync(alta);
        var aplicando = servicio.ProcesarAsync(CancellationToken.None);
        try
        {
            (await EsperaAlBloqueanteAsync(cerrojo.ProcessID, aplicando)).Should().BeTrue();
            CopiasDelTenantPropietario().Should().HaveCount(1);
            await using var propietario = Contexto(_contratista.Id, _usuarioContratista);
            var consentimiento = await propietario.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
            consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
            await propietario.SaveChangesAsync();
        }
        finally
        {
            await cerrojo.CloseAsync();
            await aplicando;
        }

        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        await using var lectura = AbrirContexto();
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        CopiasDelTenantPropietario().Should().BeEmpty();
    }

    [Fact]
    public async Task Dos_servicios_a_la_vez_dejan_una_sola_evidencia_y_una_sola_copia()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var una = AplicacionSinSesion(reloj);
        await using var otra = AplicacionSinSesion(reloj);
        using var primero = Servicio(una);
        using var segundo = Servicio(otra);
        await using var cerrojo = await BloquearDecisionAsync(alta);

        var unaAplicando = primero.ProcesarAsync(CancellationToken.None);
        (await EsperaAlBloqueanteAsync(cerrojo.ProcessID, unaAplicando)).Should().BeTrue();
        var otraAplicando = segundo.ProcesarAsync(CancellationToken.None);
        (await EsperanDosAsync()).Should().BeTrue("las dos han tomado la misma decisión y ninguna ha confirmado");
        await cerrojo.CloseAsync();
        await Task.WhenAll(unaAplicando, otraAplicando);

        var decision = await DecisionAsync(alta);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
        CopiasDelTenantPropietario().Should().HaveCount(1);
    }

    [Fact]
    public async Task Al_apagar_la_ranura_saliente_con_dos_servidores_en_la_misma_decision_el_relevo_confirma_una_vez()
    {
        var (alta, reloj) = await DecisionVencidaAsync();
        await using var saliente = AplicacionSinSesion(reloj);
        await using var entrante = AplicacionSinSesion(reloj);
        using var anterior = Servicio(saliente);
        using var relevo = Servicio(entrante);
        using var parada = new CancellationTokenSource();
        await using var cerrojo = await BloquearDecisionAsync(alta);
        var primero = anterior.ProcesarAsync(parada.Token);
        (await EsperaAlBloqueanteAsync(cerrojo.ProcessID, primero)).Should().BeTrue();
        var segundo = relevo.ProcesarAsync(default);
        try
        {
            (await EsperanDosAsync()).Should().BeTrue();
            CopiasDelTenantPropietario().Should().HaveCount(2, "ambas ranuras han preparado la copia antes de confirmar");
            saliente.GetRequiredService<IConfiguration>()[AplicacionDecisionesEnServidor.Clave] = "false";
            await parada.CancelAsync();
            await FluentActions.Awaiting(() => primero).Should().ThrowAsync<OperationCanceledException>();
            (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
            CopiasDelTenantPropietario().Should().HaveCount(1, "solo queda la copia preparada por la ranura entrante");
        }
        finally
        {
            await cerrojo.CloseAsync();
            await segundo;
        }

        (await DecisionAsync(alta)).Estado.Should().Be(EstadoVeredictoInbound.Materializado,
            "la ranura entrante debe confirmar en el relevo, antes de cualquier reintento");
        await anterior.ProcesarAsync(default);
        await relevo.ProcesarAsync(default);
        await using var pantalla = AbrirContexto();
        (await CrearMaterializacion(pantalla, pantalla, reloj).Handle(new MaterializarVeredictosInboundCommand(), default))
            .Valor.Should().Be(0);
        var decision = await DecisionAsync(alta);
        decision.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        (await pantalla.EvidenciasInbound.SingleAsync()).Id.Should().Be(decision.EvidenciaId!.Value);
        var auditoria = await pantalla.RegistrosAuditoria.SingleAsync(r => r.EntidadId == decision.EvidenciaId!.Value);
        (auditoria.TipoActor, auditoria.ActorRealUsuarioId).Should().Be((TipoActorAuditoria.Sistema, (Guid?)_usuarioLector));
        CopiasDelTenantPropietario().Should().HaveCount(1);
    }

    private async Task<(Guid Decision, RelojDeVeredictos Reloj)> DecisionVencidaAsync()
    {
        await DarCarteraAsync();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-PlazoDelServidor);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(PlazoDelServidor);
        return (alta.Valor, reloj);
    }

    /// <summary>Retiene la fila de la decisión; cerrar la conexión la suelta.</summary>
    private async Task<NpgsqlConnection> BloquearDecisionAsync(Guid decision)
    {
        var conexion = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_cadena) { Pooling = false }.ConnectionString);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand("""BEGIN; SELECT 1 FROM "VeredictosInbound" WHERE "Id" = @id FOR UPDATE""", conexion);
        orden.Parameters.AddWithValue("id", decision);
        await orden.ExecuteNonQueryAsync();
        return conexion;
    }

    private async Task<bool> EsperanDosAsync()
    {
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var consulta = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_catalog.pg_stat_activity
             WHERE datname = pg_catalog.current_database() AND wait_event_type = 'Lock'
            """, conexion);
        var limite = DateTime.UtcNow.AddSeconds(15);
        do
        {
            if ((long)(await consulta.ExecuteScalarAsync())! >= 2)
                return true;
            await Task.Delay(100);
        }
        while (DateTime.UtcNow < limite);

        return false;
    }

    private string[] CopiasDelTenantPropietario()
    {
        var carpeta = Path.Combine(_rutaArchivos, _lector.Id.ToString("N"));
        return Directory.Exists(carpeta) ? Directory.GetFiles(carpeta) : [];
    }

    [Fact]
    public async Task Sin_autorizacion_vigente_un_Administrador_cierra_a_mano_la_decision_de_otro_y_queda_a_su_nombre()
    {
        var espera = VeredictoInbound.VentanaDeshacer + CerrarVeredictoInboundCommand.Espera + TimeSpan.FromSeconds(1);
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await reloj.AvanzarAsync(-espera);
        await using var contexto = AbrirContexto();
        var alta = await RegistroPrevio(contexto, Alcance(), reloj: reloj).Handle(new RegistrarVeredictoInboundCommand(
            _contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, CancellationToken.None);
        alta.EsExitoso.Should().BeTrue();
        await reloj.AvanzarAsync(espera);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento)).Revocar(_usuarioContratista, DateTime.UtcNow);
            await tec.SaveChangesAsync();
        }
        await using var otro = Contexto(_lector.Id, _relevoLector, conAuditoria: true);
        CerrarVeredictoInboundCommandHandler Cerrar(string rol) => new(new AutorizacionInboundQuePermite(), otro, Alcance(),
            new InvalidadorAlcanceInerte(), new CurrentUserServiceFalso(_relevoLector, rol, tenantOrigenId: _lector.Id),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), otro, new VeredictoInboundRepository(otro),
            CrearRegistro(otro, otro, reloj: reloj, usuario: Relevo()), new LectorDocumentosInboundEnBase(otro), otro, otro, reloj,
            NullLogger<CerrarVeredictoInboundCommandHandler>.Instance);

        async Task<VeredictosSinAplicarInboundDto> SinAplicarAsync(Guid tenant)
        {
            await using var lista = Contexto(tenant, _relevoLector);
            return await new ObtenerVeredictosSinAplicarInboundQueryHandler(new AutorizacionInboundQuePermite(), lista, Alcance(),
                new CurrentUserServiceFalso(_relevoLector, Roles.GestorCae, tenantOrigenId: tenant),
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), lista, lista, lista,
                new DirectorioSinNombres(), reloj)
                .Handle(new(), CancellationToken.None);
        }

        var pendientes = await SinAplicarAsync(_lector.Id);
        pendientes.Total.Should().Be(1);
        pendientes.Veredictos.Should().ContainSingle().Which.Should().Match<VeredictoSinAplicarInboundDto>(
            v => v.Id == alta.Valor && !string.IsNullOrEmpty(v.Centro) && v.TipoDocumento.Length > 0);
        (await SinAplicarAsync(_contratista.Id)).Veredictos.Should().BeEmpty("el Tenant de la Empresa contratista no ve decisiones ajenas");
        await using (var datos = Contexto(_lector.Id))
        {
            (await datos.Centros.SingleAsync(c => c.Id == _contrato.CentroId)).MarcarComoEliminado(_usuarioLector);
            await datos.SaveChangesAsync();
        }
        (await SinAplicarAsync(_lector.Id)).Veredictos.Should().ContainSingle().Which.Centro.Should().BeNull("eliminado el Centro, la decisión se puede cerrar igual");

        (await Cerrar(Roles.GestorCae).Handle(new(alta.Valor), CancellationToken.None)).Error
            .Should().Be(VeredictoInboundErrores.CierraQuienValidoOAdministrador);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        (await Cerrar(Roles.Administrador).Handle(new(alta.Valor), CancellationToken.None)).Valor
            .Should().Be(CierreVeredictoInbound.CerradoSinAutorizacion);

        (await SinAplicarAsync(_lector.Id)).Total.Should().Be(0);
        (await DecisionAsync(alta.Valor)).Estado.Should().Be(EstadoVeredictoInbound.Descartado);
        await using var lectura = Contexto(_lector.Id);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        var fila = await lectura.RegistrosAuditoria.SingleAsync(r => r.EntidadId == alta.Valor && r.Accion == RegistroAuditoria.AccionDecisionCerradaSinLectura);
        fila.ActorRealUsuarioId.Should().Be(_relevoLector);
    }

    private async Task<VeredictoInbound> DecisionAsync(Guid id)
    {
        await using var contexto = Contexto(_lector.Id);
        return await contexto.VeredictosInbound.SingleAsync(v => v.Id == id);
    }

    private async Task DarCarteraAsync()
    {
        await using var datos = Contexto(_lector.Id);
        var ahora = DateTime.UtcNow;
        var operacion = AsignacionOperacion.Raiz(_lector.Id, ServicioCae.Outbound, ahora, ahora);
        datos.AsignacionesOperacion.Add(operacion);
        datos.AsignacionesCartera.Add(AsignacionCartera.Interna(operacion, _usuarioLector, AmbitoAsignacion.Universal, ahora, null, ahora));
        await datos.SaveChangesAsync();
    }

    private static AplicacionDecisionesInboundHostedService Servicio(ServiceProvider aplicacion) =>
        new(aplicacion.GetRequiredService<IServiceScopeFactory>(), eleccionLider: null!, aplicacion.GetRequiredService<TimeProvider>(),
            NullLogger<AplicacionDecisionesInboundHostedService>.Instance, aplicacion.GetRequiredService<AplicacionDecisionesEnServidor>());

    private ServiceProvider AplicacionSinSesion(TimeProvider reloj)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = _cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = _rutaArchivos,
            ["Despliegue:Identificador"] = "staging",
            [AplicacionDecisionesEnServidor.Clave] = "true",
            [DisponibilidadColaInicioInbound.Clave] = "true",
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        builder.Services.AddValidacionInbound(builder.Configuration);
        // El de la prueba: la decisión, el servicio, el comando y el disparador miran la misma hora.
        builder.Services.AddSingleton(reloj);
        // Salvo la firma del contexto RLS: PostgreSQL comprueba su caducidad con la hora real.
        builder.Services.AddSingleton(sp => new FirmanteContextoRls(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IDataProtectionProvider>(), TimeProvider.System, sp.GetRequiredService<ILogger<FirmanteContextoRls>>()));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddLocalization();
        builder.Services.AddSingleton<IDataProtectionProvider>(_proteccion);
        // Como Program.cs.
        builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
        builder.Services.AddScoped<IActorAuditoria, ActorAuditoriaDesdeSesion>();
        builder.Services.AddScoped<IClienteActivoSeleccionado, ClienteActivoSeleccionado>();
        builder.Services.AddSingleton<RegistroSeleccionVigente>();
        builder.Services.AddScoped<IGuardaSeleccionVigente, GuardaSeleccionVigente>();
        builder.Services.AddScoped<ITenantActual, TenantActual>();
        builder.Services.AddScoped<AuthenticationStateProvider, SinCircuitoAbierto>();
        return builder.Services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Los nombres de las cuentas no son de esta prueba.</summary>
    private sealed class DirectorioSinNombres() : DirectorioUsuariosTenant(null!, null!, null!, null!, null!, null!)
    {
        public override Task<IReadOnlyDictionary<Guid, string>> ObtenerNombresVisiblesAsync(
            IReadOnlyCollection<Guid> usuarioIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
    }

    /// <summary>Fuera de un circuito, el proveedor de Blazor lanza.</summary>
    private sealed class SinCircuitoAbierto : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => throw new InvalidOperationException();
    }
}
