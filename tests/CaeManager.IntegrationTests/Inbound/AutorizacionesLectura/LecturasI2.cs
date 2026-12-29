using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerLecturaInbound;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Plataforma;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    internal async Task<Type[]> LecturasI2Async()
    {
        // El mismo Tenant TEC confirma a los dos Tenants TCE. Ninguno puede usar el contrato del otro.
        var referencia = $"{_contratista.Id:N}/empresa-i2.pdf";
        var documento = Documento.DeEmpresa(_empresaPropia, _tipoDeEmpresa, _hoy, VigenciaDocumento.NoCaduca, referencia);
        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            tec.Documentos.Add(documento);
            tec.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_otroLector.Id, _usuarioContratista, DateTime.UtcNow));
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _otroLector.Id, _deOtroLector.Id, _deOtroLector.CentroId, _ana, _usuarioContratista, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _contratista.Id);
        var corte = new ActividadCatalogo("corte-prueba", "Corte");
        var pintura = new ActividadCatalogo("pintura-prueba", "Pintura");
        await using (var semilla = Contexto(_lector.Id))
        {
            semilla.CatalogoActividades.AddRange(corte, pintura);
            await semilla.SaveChangesAsync();
        }
        var tipoX = await ObservarI2Async(_lector.Id, _vigente);
        var tipoY = await ObservarI2Async(_otroLector.Id, _deOtroLector);
        await ProbarAsync(_lector.Id, _usuarioLector, Roles.GestorCae, _vigente, _deOtroLector, tipoX);
        await ProbarAsync(_otroLector.Id, _usuarioOtroLector, Roles.Administrador, _deOtroLector, _vigente, tipoY);
        return [typeof(ObtenerArchivoInboundQuery), typeof(PrepararExpedienteInspeccionInboundQuery),
            typeof(ObtenerInformeCumplimientoInboundQuery), typeof(ConfigurarMatrizConcurrenciaCentroCommand),
            typeof(PlanificarCentroCommand), typeof(LineaInboundVigenteIdQuery)];

        async Task ProbarAsync(Guid tenant, Guid persona, string rol, ContratoAcceso propio, ContratoAcceso ajeno, Guid tipo)
        {
            var usuario = new CurrentUserServiceFalso(persona, rol, tenantOrigenId: tenant, papel: PapelActivo.TenantDeOrigen);
            await using var db = Contexto(tenant, usuarioActual: usuario);
            var visibilidad = new AlcanceDatosServiceFalso();
            var capacidad = new AutorizacionInbound(usuario);
            var originales = new OriginalesDePrueba();
            var apertura = new ObtenerArchivoInboundQueryHandler(db, visibilidad, usuario,
                new LectorDocumentosInboundEnBase(db), originales, capacidad, db, db);
            (await apertura.Handle(new(ajeno.Id, documento.Id), default)).Should().BeNull();
            originales.Aperturas.Should().BeEmpty();
            (await apertura.Handle(new(propio.Id, documento.Id), default))!.Contenido.Should().Equal(1, 2, 3);
            originales.Aperturas.Should().Equal(referencia);

            var actual = new TenantActualAmbiental { TenantId = tenant };
            // Ambos Tenants beneficiarios tienen una línea vigente. Solo cambia el objetivo de la Sesión Privilegiada.
            var linea = await db.ProductosContratados.Where(p => p.TenantId == tenant).Select(p => p.Id).SingleAsync();
            var consultaLinea = new LineaInboundVigenteIdQuery();
            var fueraDeSesion = await new LineaInboundVigenteIdQueryHandler(db, actual, new AprovisionamientoI2(ajeno.TenantId))
                .Handle(consultaLinea, default);
            fueraDeSesion.EsFallido.Should().BeTrue();
            fueraDeSesion.Error.Codigo.Should().Be("LineaInbound.NoAutorizado");
            var vigente = await new LineaInboundVigenteIdQueryHandler(db, actual, new AprovisionamientoI2(tenant))
                .Handle(consultaLinea, default);
            vigente.EsExitoso.Should().BeTrue();
            vigente.Valor.Should().Be(linea);

            var registro = new RegistroI2();
            var expediente = new PrepararExpedienteInspeccionInboundQueryHandler(capacidad, visibilidad,
                new InvalidadorAlcanceInerte(), db, db, db, db, db, usuario,
                new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(persona)), actual, registro, TimeProvider.System);
            PrepararExpedienteInspeccionInboundQuery Peticion(ContratoAcceso contrato) =>
                new(contrato.Id, contrato.Participaciones.Single().Id, null, _hoy);
            (await expediente.Handle(Peticion(ajeno), default)).Should().BeNull();
            registro.Contratos.Should().BeEmpty();
            var copia = await expediente.Handle(Peticion(propio), default);
            copia!.ContratoAccesoId.Should().Be(propio.Id);
            copia.EstadosObservados.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(tipo);
            registro.Contratos.Should().Equal(propio.Id);

            await using var servicios = new ServiceCollection()
                .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(
                    new LineaInboundVigenteQueryHandler(db, actual, TimeProvider.System))
                .BuildServiceProvider();
            var informe = await new ObtenerInformeCumplimientoInboundQueryHandler(db, db, db, db, db, db,
                visibilidad, capacidad, usuario, new Mediator(servicios), new InvalidadorAlcanceInerte())
                .Handle(new(), default);
            var centro = informe!.Centros.Should().ContainSingle().Which;
            centro.CentroId.Should().Be(propio.CentroId).And.NotBe(ajeno.CentroId);
            centro.EmpresasContratistas.Select(e => e.EmpresaContratistaId)
                .Should().Equal(propio.Participaciones.Single().EmpresaContratistaId);

            var matrices = new MatricesConcurrenciaCentro(db);
            var plan = new PlanificacionCentro(db);
            var matriz = new ConfigurarMatrizConcurrenciaCentroCommandHandler(capacidad, matrices, visibilidad,
                new InvalidadorAlcanceInerte(), actual, usuario, new Mediator(servicios), new TransaccionDeComando(db),
                TimeProvider.System);
            var zonas = new PlanificarCentroCommandHandler(capacidad, matrices, plan, visibilidad,
                new InvalidadorAlcanceInerte(), actual, usuario, new Mediator(servicios), new TransaccionDeComando(db),
                TimeProvider.System);
            ConfigurarMatrizConcurrenciaCentroCommand Configurar(Guid id) =>
                new(id, null, [new ParActividades(corte.Id, pintura.Id)]);
            var fuera = await matriz.Handle(Configurar(ajeno.CentroId), default);
            fuera.EsFallido.Should().BeTrue();
            fuera.Error.Codigo.Should().Be("MatrizConcurrencia.NoDisponible");
            var fueraZona = await zonas.Handle(new(ajeno.CentroId, new CrearZona("Nave I2")), default);
            fueraZona.EsFallido.Should().BeTrue();
            fueraZona.Error.Codigo.Should().Be("PlanificacionCentro.NoDisponible");
            var revision = await matriz.Handle(Configurar(propio.CentroId), default);
            revision.EsExitoso.Should().BeTrue();
            var zona = await zonas.Handle(new(propio.CentroId, new CrearZona("Nave I2")), default);
            zona.EsExitoso.Should().BeTrue();
            await using var control = Contexto(tenant, usuarioActual: usuario);
            (await new MatricesConcurrenciaCentro(control).ActualAsync(propio.CentroId, default))!.Id
                .Should().Be(revision.Valor);
            (await control.Set<ZonaTrabajoCentro>().Where(z => z.CentroId == propio.CentroId)
                .Select(z => z.Id).ToListAsync()).Should().Equal(zona.Valor);
        }
    }

    private async Task<Guid> ObservarI2Async(Guid tenant, ContratoAcceso contrato)
    {
        await using var db = Contexto(tenant);
        var participacion = contrato.Participaciones.Single();
        var tipo = new TipoDocumento("Seguro I2", null, false, 1, AmbitoAplicacion.Empresa,
            sensibilidad: SensibilidadDocumental.SinDatosPersonales);
        var estado = new EstadoCumplimientoInbound(contrato.Id, participacion.Id,
            participacion.EmpresaContratistaId, Guid.Empty, tipo.Id);
        db.AddRange(tipo, VigenciaCumplimientoInbound.Observar(contrato, _hoy, null, null)!, estado,
            estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, _hoy)!);
        await db.SaveChangesAsync();
        return tipo.Id;
    }

    private sealed class AprovisionamientoI2(Guid objetivo) : ISesionPrivilegiadaActual
    {
        private readonly SesionPrivilegiadaActiva _sesion =
            new(Guid.NewGuid(), Guid.NewGuid(), objetivo, CapacidadPrivilegio.Aprovisionamiento, null);

        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<SesionPrivilegiadaActiva?>(_sesion);

        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            ObtenerAsync(cancellationToken);
    }

    private sealed class RegistroI2 : IRegistroExportacionService
    {
        internal List<Guid> Contratos { get; } = [];

        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default)
        {
            Contratos.Add(Guid.Parse(criterios["contratoId"]));
            return Task.CompletedTask;
        }
    }
}
