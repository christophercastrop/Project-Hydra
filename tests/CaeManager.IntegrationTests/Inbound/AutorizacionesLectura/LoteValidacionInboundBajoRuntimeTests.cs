using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.LecturaInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.FileStorage;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.FileStorage;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    // Solo se simulan las acreditaciones pendientes de B-26. El original, los dos permisos de lectura,
    // el bloqueo, la ventana, la protección de los comprobantes y los guardados usan los adaptadores reales.
    private sealed class LecturaCorrecta : IAcreditacionLoteInbound
    {
        public AcreditacionLoteInbound Datos { get; } = new(Guid.NewGuid(), Guid.NewGuid(),
            Convert.ToHexString(SHA256.HashData(ContenidoOriginal)).ToLowerInvariant(),
            Renovacion: true, TodoCorrecto: true, AptitudMedica: false, RiesgoEspecial: false, Maquinaria: false, SubidoPorQuienValida: false);

        public Task<AcreditacionLoteInbound?> ObtenerAsync(ElementoLoteValidacionInbound elemento, CancellationToken ct) =>
            Task.FromResult<AcreditacionLoteInbound?>(Datos);
    }

    private readonly LecturaCorrecta _lecturaCorrecta = new();
    private Guid _segundoClienteEmpresarial;
    private AlcanceDatosServiceFalso AmbasCarteras() => new(clienteIds: [_cliente, _segundoClienteEmpresarial]);
    private IAlmacenOriginalesInbound Originales() =>
        new AdaptadorAlmacenOriginalesInbound(new LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id)));

    private RegistrarVeredictoInboundCommandHandler RegistroPrevio(
        CaeManagerDbContext db, IAlcanceDatosService? cartera = null, IUnitOfWork? unidad = null, TimeProvider? reloj = null,
        IAlmacenOriginalesInbound? originales = null) =>
        new(new AutorizacionInboundQuePermite(), db, db, db, cartera ?? AmbasCarteras(), Usuario(),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)), new LectorDocumentosInboundEnBase(db),
            originales ?? Originales(), db, db, new VeredictoInboundRepository(db), unidad ?? db, reloj ?? TimeProvider.System,
            SerializarFechas(db, cartera as IInvalidadorAlcance), _lecturaCorrecta, new ProteccionLoteInbound(_proteccion));

    private DeshacerVeredictoInboundCommandHandler DeshacerLote(
        CaeManagerDbContext db, IAlcanceDatosService? cartera = null, TimeProvider? reloj = null) =>
        new(new AutorizacionInboundQuePermite(), db, cartera ?? AmbasCarteras(), Usuario(), new VeredictoInboundRepository(db),
            db, reloj ?? TimeProvider.System, db, new ProteccionLoteInbound(_proteccion), new TransaccionDeComando(db),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)));

    private async Task<RegistrarVeredictoInboundCommand> PrepararLoteAsync()
    {
        ContratoAcceso segundo;
        await using (var db = Contexto(_lector.Id))
        {
            var empresa = Empresa.CrearComoCliente("Segundo Cliente empresarial", "B10380202", false, null, null);
            _segundoClienteEmpresarial = empresa.Id;
            db.Empresas.Add(empresa);
            var centro = new Centro(empresa.Id, empresa.Id, "Segundo Centro");
            db.Centros.Add(centro);
            await db.SaveChangesAsync();
            segundo = ContratoAcceso.Crear(empresa.Id, centro.Id, _contrato.EmpresaContratistaId, _hoy.AddDays(-10), null, null);
            segundo.VincularTenantContratista(_contratista.Id);
            db.ContratosAcceso.Add(segundo);
            await db.SaveChangesAsync();
            await PedidosDelCentroDePrueba.PedirAsync(db, centro.Id, _pedidos);
        }
        await using (var db = Contexto(_contratista.Id, _usuarioContratista))
        {
            db.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _lector.Id, segundo.Id, segundo.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await db.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);

        await using var contexto = AbrirContexto();
        var apertura = await new ObtenerArchivoParaValidarInboundQueryHandler(contexto, AmbasCarteras(), Usuario(),
            new LectorDocumentosInboundEnBase(contexto), Originales(), new AutorizacionInboundQuePermite(), contexto, contexto,
            new ProteccionLoteInbound(_proteccion)).Handle(new(_contrato.Id, _formacion) { ParaLote = true }, CancellationToken.None);
        var grupo = new GrupoValidacionInboundDto(_ana, _lecturaCorrecta.Datos.PlantillaId, _lecturaCorrecta.Datos.RequisitoId,
            [_contrato.Id, segundo.Id]);
        return new(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaVista: null)
        {
            IdentidadVista = new("12345678Z"),
            Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal),
            Lote = new(grupo, apertura!.AperturaLote!, true)
        };
    }

    [Fact]
    public async Task La_revision_confirmada_se_relee_en_otro_contexto_y_queda_auditado_el_autor()
    {
        var fallos = FallosValidacionInbound.Identidad | FallosValidacionInbound.Emision;
        Guid id;
        await using (var escritura = Contexto(_lector.Id, _usuarioLector, conAuditoria: true))
        {
            var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
            {
                IdentidadVista = new("12345678Z"),
                Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal),
                Revision = new(fallos, true)
            };
            id = (await RegistroPrevio(escritura, Alcance()).Handle(comando, default)).Valor;
        }
        await using var lectura = AbrirContexto();
        var fila = await lectura.VeredictosInbound.SingleAsync(v => v.Id == id);
        fila.CriteriosIncumplidos.Should().Be(fallos);
        fila.IdentidadConfirmada.Should().BeTrue();
        fila.RegistradoPorUsuarioId.Should().Be(_usuarioLector);
        (await lectura.RegistrosAuditoria.AnyAsync(r => r.EntidadId == id && r.ActorRealUsuarioId == _usuarioLector)).Should().BeTrue();
    }

    [Fact]
    public async Task El_comprobante_de_descarga_sin_visor_no_permite_el_lote()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        var resultado = await RegistroPrevio(contexto).Handle(comando with { Visualizacion = null }, default);
        resultado.Error.Should().Be(VeredictoInboundErrores.LoteNoAdmitido);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_original_serializa_el_lote_y_el_veredicto_individual_del_segundo_contrato(bool lotePrimero)
    {
        var lote = await PrepararLoteAsync();
        var individual = lote with { Lote = null, HuellaVista = HuellaOriginal, ContratoAccesoId = lote.Lote!.Grupo.Contratos[1] };
        var pausa = new PausaAntesDelCommit();
        await using var primero = Contexto(_lector.Id, _usuarioLector, extra: pausa, conAuditoria: true);
        await using var segundo = Contexto(_lector.Id, _usuarioLector, conAuditoria: true);
        var ganador = RegistroPrevio(primero).Handle(lotePrimero ? lote : individual, CancellationToken.None);
        Task<Result<Guid>>? perdedor = null;
        try
        {
            var pid = await pausa.Alcanzada.Task.WaitAsync(TimeSpan.FromSeconds(30));
            perdedor = RegistroPrevio(segundo).Handle(lotePrimero ? individual : lote, CancellationToken.None);
            (await EsperaAlBloqueanteAsync(pid, perdedor)).Should().BeTrue();
        }
        finally
        {
            pausa.Soltar.TrySetResult();
            await ((Task)ganador).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (perdedor is not null)
                await ((Task)perdedor).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        (await ganador).EsExitoso.Should().BeTrue();
        (await perdedor!).Error.Should().Be(VeredictoInboundErrores.EnVentana);
        await using var lectura = AbrirContexto();
        var filas = await lectura.VeredictosInbound.ToListAsync();
        filas.Select(v => v.ContratoAccesoId).Should().BeEquivalentTo(lotePrimero
            ? lote.Lote!.Grupo.Contratos : new[] { individual.ContratoAccesoId });
        filas.Should().OnlyContain(v => v.Via == (lotePrimero ? ViaVeredictoInbound.Lote : ViaVeredictoInbound.Manual));
        var auditorias = await lectura.RegistrosAuditoria.Where(r => r.EntidadTipo == nameof(VeredictoInbound)).ToListAsync();
        auditorias.Select(a => a.EntidadId).Should().BeEquivalentTo(filas.Select(v => v.Id));
        auditorias.Should().OnlyContain(a => a.Accion == (lotePrimero ? "Validado en lote" : "Creado")
            && a.ActorRealUsuarioId == _usuarioLector);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
    }

    private sealed class OriginalesConPausa(IAlmacenOriginalesInbound reales, Func<Task> alAbrir) : IAlmacenOriginalesInbound
    {
        public async Task<Stream> AbrirOriginalAsync(ArchivoInboundDto archivo, CancellationToken cancellationToken = default)
        {
            await alAbrir();
            return await reales.AbrirOriginalAsync(archivo, cancellationToken);
        }
    }

    [Fact]
    public async Task Una_peticion_que_ya_habia_empezado_no_vuelve_a_validar_lo_que_otra_valido_y_deshizo()
    {
        var comando = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) };
        await using var primero = Contexto(_lector.Id, _usuarioLector, conAuditoria: true);
        await using var segundo = Contexto(_lector.Id, _usuarioLector, conAuditoria: true);
        // La segunda ya pasó sus comprobaciones previas y todavía no ha pedido el bloqueo del Documento original.
        var originales = new OriginalesConPausa(Originales(), async () =>
        {
            var alta = await RegistroPrevio(primero).Handle(comando, CancellationToken.None);
            alta.EsExitoso.Should().BeTrue();
            (await DeshacerLote(primero).Handle(new(alta.Valor), CancellationToken.None)).EsExitoso.Should().BeTrue();
        });

        var resultado = await RegistroPrevio(segundo, originales: originales).Handle(comando, CancellationToken.None);

        resultado.Error.Should().Be(VeredictoInboundErrores.OtraDecisionMientras);
        await using var lectura = AbrirContexto();
        (await lectura.VeredictosInbound.SingleAsync()).Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        (await lectura.EvidenciasInbound.AnyAsync()).Should().BeFalse();
        // Una decisión posterior, tomada con lo deshecho ya guardado, sí se registra.
        (await RegistroPrevio(lectura).Handle(comando, CancellationToken.None)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_fallo_tras_el_guardado_revierte_los_dos_veredictos_y_sus_auditorias()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector, conAuditoria: true);
        var fallo = new UnidadDeTrabajoDePrueba(async ct =>
        {
            await contexto.SaveChangesAsync(ct);
            (await contexto.VeredictosInbound.CountAsync(ct)).Should().Be(2);
            (await contexto.RegistrosAuditoria.CountAsync(a => a.Accion == "Validado en lote", ct)).Should().Be(2);
            throw new InvalidOperationException("Fallo antes de confirmar.");
        });
        var registrar = () => RegistroPrevio(contexto, unidad: fallo).Handle(comando, CancellationToken.None);
        await registrar.Should().ThrowAsync<InvalidOperationException>().WithMessage("Fallo antes de confirmar.");
        await using var lectura = AbrirContexto();
        (await lectura.VeredictosInbound.AnyAsync()).Should().BeFalse();
        (await lectura.RegistrosAuditoria.AnyAsync(a => a.EntidadTipo == nameof(VeredictoInbound))).Should().BeFalse();
    }

    [Fact]
    public async Task El_cambio_del_archivo_mientras_espera_el_lote_anula_todos_los_veredictos()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => RegistroPrevio(contexto).Handle(comando, CancellationToken.None),
            async propietario =>
            {
                var original = await propietario.Documentos.SingleAsync(d => d.Id == _formacion);
                original.AdjuntarArchivo($"{_contratista.Id:N}/firmado.pdf");
                await propietario.SaveChangesAsync();
            });
        resultado.Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Retirar_a_la_Trabajadora_solo_del_segundo_contrato_durante_el_bloqueo_anula_el_lote()
    {
        var comando = await PrepararLoteAsync();
        var segundo = comando.Lote!.Grupo.Contratos[1];
        await using var contexto = AbrirContexto();
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => RegistroPrevio(contexto).Handle(comando, CancellationToken.None),
            async propietario =>
            {
                var asignacion = await propietario.AsignacionesTrabajadorContratoAcceso
                    .SingleAsync(a => a.TrabajadorId == _ana && a.ContratoAccesoId == segundo);
                asignacion.Retirar(_usuarioContratista, DateTime.UtcNow);
                await propietario.SaveChangesAsync();
            });

        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Perder_solo_el_segundo_contrato_mientras_se_espera_el_original_impide_el_lote()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        var cartera = new CarteraMemoizada(_segundoClienteEmpresarial, _cliente);
        var resultado = await CambiarMientrasEsperaElBloqueoAsync(
            () => RegistroPrevio(contexto, cartera).Handle(comando, CancellationToken.None),
            _ =>
            {
                cartera.Revocar();
                return Task.CompletedTask;
            });
        resultado.Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Registrar_y_deshacer_el_lote_exige_cartera_sobre_ambos_contratos()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        (await RegistroPrevio(contexto, Alcance()).Handle(comando, CancellationToken.None)).Error.Should().Be(EvidenciaInboundErrores.NoEncontrada);
        (await contexto.VeredictosInbound.AnyAsync()).Should().BeFalse();
        var alta = (await RegistroPrevio(contexto).Handle(comando, CancellationToken.None)).Should().BeOfType<ResultadoLoteInbound>().Subject;
        var deshacer = new DeshacerVeredictoInboundCommand(alta.Valor) { ComprobanteLote = alta.ComprobanteDeshacer };
        (await DeshacerLote(contexto, Alcance()).Handle(deshacer, CancellationToken.None)).Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        (await contexto.VeredictosInbound.AsNoTracking().ToListAsync()).Should().HaveCount(2)
            .And.OnlyContain(v => v.Estado == EstadoVeredictoInbound.EnVentana);
    }

    [Fact]
    public async Task Con_ambas_carteras_se_deshacen_los_dos_veredictos_y_otro_Tenant_propietario_no_ve_el_lote()
    {
        var comando = await PrepararLoteAsync();
        var reloj = await RelojDeVeredictos.FijarAsync(_cadena);
        await using var contexto = AbrirContexto();
        var alta = (await RegistroPrevio(contexto, reloj: reloj).Handle(comando, CancellationToken.None))
            .Should().BeOfType<ResultadoLoteInbound>().Subject;
        var deshacer = new DeshacerVeredictoInboundCommand(alta.Valor) { ComprobanteLote = alta.ComprobanteDeshacer };
        (await DeshacerLote(contexto, reloj: reloj).Handle(deshacer, CancellationToken.None)).EsExitoso.Should().BeTrue();
        var filas = await contexto.VeredictosInbound.AsNoTracking().ToListAsync();
        filas.Should().HaveCount(2).And.OnlyContain(v => v.Estado == EstadoVeredictoInbound.Deshecho);
        filas.Should().OnlyContain(v => v.EfectivoDesdeUtc == alta.EfectivoDesdeUtc.UtcDateTime);
        filas.Select(v => v.ContratoAccesoId).Should().BeEquivalentTo(comando.Lote!.Grupo.Contratos);
        await using var ajeno = Contexto(_otro.Id, _usuarioOtro);
        (await ajeno.VeredictosInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task El_reloj_de_PostgreSQL_impide_deshacer_el_lote_aunque_la_aplicacion_siga_en_plazo()
    {
        var comando = await PrepararLoteAsync();
        await using var contexto = AbrirContexto();
        var alta = (await RegistroPrevio(contexto).Handle(comando, CancellationToken.None)).Should().BeOfType<ResultadoLoteInbound>().Subject;
        var reloj = new RelojDeLote(DateTimeOffset.UtcNow);
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        var resultado = await DeshacerLote(contexto, reloj: reloj)
            .Handle(new(alta.Valor) { ComprobanteLote = alta.ComprobanteDeshacer }, CancellationToken.None);
        resultado.Error.Should().Be(VeredictoInboundErrores.PlazoPasado);
        await using var lectura = AbrirContexto();
        (await lectura.VeredictosInbound.ToListAsync()).Should().HaveCount(2)
            .And.OnlyContain(v => v.Estado == EstadoVeredictoInbound.EnVentana);
    }

    private sealed class RelojDeLote(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }
}
