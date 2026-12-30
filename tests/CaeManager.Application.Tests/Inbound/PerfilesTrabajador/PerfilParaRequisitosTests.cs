using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Inbound.PerfilesTrabajador;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Inbound.ContratosAcceso;
using CaeManager.Application.Tests.Inbound.Requisitos;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.PerfilesTrabajador;

public class PerfilParaRequisitosTests
{
    private readonly Guid _tce = Guid.NewGuid(), _origen = Guid.NewGuid(), _persona = Guid.NewGuid();
    private readonly ContratoAcceso _contrato = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new DateOnly(2026, 3, 1), null, null);
    private readonly PuestoCatalogo _declarado = PuestoCatalogo.Nuevo("montaje", "Montaje");
    private readonly PuestoCatalogo _corregido = PuestoCatalogo.Nuevo("soldadura", "Soldadura");
    private readonly Fuente _fuente = new();
    private readonly TimeProvider _reloj = new Reloj();
    private DateOnly Hoy => DiaDeNegocio.Hoy(_reloj);

    public PerfilParaRequisitosTests()
    {
        Sellar(_contrato);
        _fuente.Fila = new(_tce, _contrato.Id, _origen, Hoy, new(_persona, _declarado.Codigo, [], []));
    }

    private void Sellar(EntidadConTenant entidad) =>
        typeof(EntidadConTenant).GetProperty(nameof(EntidadConTenant.TenantId))!.SetValue(entidad, _tce);

    private Task<PerfilParaRequisitos?> Consultar(bool visible = true)
    {
        var contratos = new ContratosAccesoQueryContextFalso();
        contratos.ListaContratos.Add(_contrato);
        var catalogo = new CatalogoBaseQueryContextFalso();
        catalogo.Puestos.AddRange([_declarado, _corregido]);
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
            clienteIdsVisibles: [visible ? _contrato.ClienteEmpresarialId : Guid.NewGuid()]);
        return new ConsultarPerfilParaRequisitos(new AutorizacionInboundQuePermite(), contratos, cartera, new Usuario(),
            _fuente, _fuente, catalogo, _reloj).ConsultarAsync(_contrato.Id, _persona, default);
    }

    [Fact]
    public async Task Declaracion_correccion_y_retirada_coinciden_con_la_simulacion_sin_arrastrar_el_puesto_anterior()
    {
        var tipo = new TipoDocumento("Formación", null, false, 1, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        PlantillaRequisitos[] plantillas = [PlantillaRequisitos.ParaPuesto(_declarado), PlantillaRequisitos.ParaPuesto(_corregido)];
        foreach (var plantilla in plantillas)
        {
            Sellar(plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec)));
            Sellar(plantilla);
        }

        await Comparar(0);
        _fuente.Actual = CorreccionPerfilTrabajador.Corregir(_contrato.Id, _origen, _persona, _corregido, [], [], Hoy);
        Sellar(_fuente.Actual);
        await Comparar(1);
        _fuente.Actual = null;
        await Comparar(0);

        async Task Comparar(int indice)
        {
            var perfil = (await Consultar())!;
            plantillas[indice].PuestoId.Should().Be(perfil.Efectivo.PuestoId);
            var repositorio = new PlantillaRequisitosRepositorioFalso();
            repositorio.Plantillas.AddRange(plantillas);
            var tipos = new TiposDocumentoQueryContextFalso();
            tipos.ListaTiposDocumento.Add(tipo);
            var vecino = Guid.NewGuid();
            var exigencias = await ValoradorRequisitoInbound.ExigidosAsync(new ContratosAccesoQueryContextFalso(),
                new ConPerfiles(repositorio, perfil.Efectivo), tipos, _contrato.CentroId, [_contrato], Hoy, false, default,
                sujetos: [(_contrato.Id, _persona), (_contrato.Id, vecino)]);
            exigencias.Pedidos(_contrato.Id, null, EntidadRequisito.Trabajador, _persona)
                .Single().Niveles.Single().Requisito!.Id.Should().Be(plantillas[indice].Requisitos.Single().Id);
            exigencias.De(_contrato, EntidadRequisito.Trabajador, _persona).Should().ContainSingle();
            exigencias.De(_contrato, EntidadRequisito.Trabajador, vecino).Should().BeEmpty();
            exigencias.Pedidos(_contrato.Id, null, EntidadRequisito.Trabajador, null).Should().BeEmpty();
            var calculado = (await perfil.CalcularAsync([], TipoContratacion.CuentaAjena,
                new PlantillasRequisitosQueryContextFalso(repositorio), [], [], [], default)).Single();
            var simulado = ResolucionRequisitosPorCapas.SimularParaTrabajador([], _tce, _contrato.Id, 0, _origen, _persona,
                TipoContratacion.CuentaAjena, Hoy, new(_tce, _contrato.Id, _origen, _persona, _declarado.Id, [], []),
                _fuente.Actual is { } actual ? [actual] : [], plantillas, [], [], []).Single();
            calculado.Niveles.Single().Requisito!.Id.Should().Be(plantillas[indice].Requisitos.Single().Id)
                .And.Be(simulado.Niveles.Single().Requisito!.Id);
        }
    }

    [Fact]
    public async Task Otra_cartera_no_lee_y_sin_consentimiento_no_se_consulta_la_correccion()
    {
        (await Consultar(visible: false)).Should().BeNull();
        _fuente.Lecturas.Should().Be(0);
        _fuente.Fila = _fuente.Fila! with { ContratoId = Guid.NewGuid() };
        (await Consultar()).Should().BeNull();
        _fuente.Fila = null;
        (await Consultar()).Should().BeNull();
        _fuente.Lecturas.Should().Be(2);
        _fuente.Correcciones.Should().Be(0);
    }

    private sealed class Reloj : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class ConPerfiles(PlantillaRequisitosRepositorioFalso repositorio, PerfilLeidoParaSimulacion perfil)
        : PlantillasRequisitosQueryContextFalso(repositorio), ILotePerfilesAsignados
    {
        public Task<IReadOnlyList<PerfilLeidoParaSimulacion>> LeerPerfilesAsync(
            (Guid Contrato, Guid Trabajador)[] pares, CancellationToken ct)
        {
            pares.Should().Contain((perfil.ContratoAccesoId, perfil.TrabajadorId));
            return Task.FromResult<IReadOnlyList<PerfilLeidoParaSimulacion>>([perfil]);
        }
    }

    private sealed class Fuente : ILecturaPerfilAsignado, ICorreccionPerfilTrabajadorRepository
    {
        public DeclaracionAsignada? Fila { get; set; }
        public CorreccionPerfilTrabajador? Actual { get; set; }
        public int Lecturas { get; private set; }
        public int Correcciones { get; private set; }

        public Task<DeclaracionAsignada?> LeerAsync(Guid contratoId, Guid trabajadorId, CancellationToken ct)
        {
            Lecturas++;
            return Task.FromResult(Fila);
        }

        public Task<CorreccionPerfilTrabajador?> ObtenerVigenteAsync(Guid contratoAccesoId, Guid tenantOrigenId,
            Guid trabajadorOrigenId, DateOnly dia, CancellationToken cancellationToken)
        {
            Correcciones++;
            return Task.FromResult(Actual);
        }

        public Task<CorreccionPerfilTrabajador?> ObtenerUltimaAsync(Guid contratoAccesoId, Guid tenantOrigenId,
            Guid trabajadorOrigenId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Agregar(CorreccionPerfilTrabajador correccion) => throw new NotSupportedException();
    }

    private sealed class Usuario : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>("GestorCae");
        public Task<string?> ObtenerRolOrigenAsync() => ObtenerRolEfectivoAsync();
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }
}
