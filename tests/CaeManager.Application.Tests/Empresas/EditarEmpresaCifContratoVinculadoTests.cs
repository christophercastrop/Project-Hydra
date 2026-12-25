using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comercial;
using CaeManager.Application.Tests.Configuracion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Empresas;

/// <summary>
/// DECISION_LOG 2026-12-05: <see cref="EditarEmpresaCommandHandler"/> no cambia el CIF de la Empresa contratista de un
/// contrato de acceso vinculado y no finalizado. Pregunta a <see cref="IUsoCifEmpresaContratista"/> solo si el CIF cambia,
/// y sin el puerto falla cerrado. El puerto falso evalúa el mismo criterio que la implementación de Inbound.
/// </summary>
public class EditarEmpresaCifContratoVinculadoTests
{
    private const string CifActual = "P1234567D";
    private const string CifNuevo = "B12345674";

    private static readonly DateOnly Hoy = DateOnly.FromDateTime(DateTime.UtcNow);

    private readonly EmpresaRepositorioFalso _repo = new();
    private readonly UnitOfWorkFalso _unidad = new();
    private readonly Empresa _empresa = Empresa.CrearComoCliente("Empresa contratista", CifActual, false, null, null);
    private readonly Guid _clienteEmpresarialId = Guid.NewGuid();

    public EditarEmpresaCifContratoVinculadoTests() => _repo.Agregar(_empresa);

    public enum EstadoDePrueba
    {
        PendienteDeConfirmar,
        PendienteConCierreRealDeLaVersionAnterior,
        Activo,
        Suspendido,
        Finalizado,
        FinalizadoPorCierreRealDeLaVersionAnterior,
        SuspendidoConCierreRealDeLaVersionAnterior,
        Cancelado,
        Rechazado,
    }

    [Theory]
    [InlineData(EstadoDePrueba.PendienteDeConfirmar)]
    [InlineData(EstadoDePrueba.PendienteConCierreRealDeLaVersionAnterior)]
    [InlineData(EstadoDePrueba.Activo)]
    [InlineData(EstadoDePrueba.Suspendido)]
    public async Task Cambiar_el_CIF_con_un_contrato_vinculado_sin_finalizar_se_rechaza_sin_guardar(EstadoDePrueba estado)
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(estado));

        var resultado = await Ejecutar(puerto, CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado");
        resultado.Error.Mensaje.Should().Contain("contrato de acceso vinculado sin finalizar")
            .And.NotContainAny("Tenant", "TEC", "TCE", "Inbound");
        _unidad.VecesGuardado.Should().Be(0);
        _empresa.Cif.Should().Be(CifActual);
        puerto.Preguntados.Should().Equal([_empresa.Id]);
    }

    [Theory]
    [InlineData(EstadoDePrueba.Finalizado)]
    [InlineData(EstadoDePrueba.FinalizadoPorCierreRealDeLaVersionAnterior)]
    [InlineData(EstadoDePrueba.SuspendidoConCierreRealDeLaVersionAnterior)]
    [InlineData(EstadoDePrueba.Cancelado)]
    [InlineData(EstadoDePrueba.Rechazado)]
    public async Task Con_el_contrato_vinculado_en_un_estado_final_el_CIF_se_cambia(EstadoDePrueba estado)
    {
        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(estado)), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
        _unidad.VecesGuardado.Should().Be(1);
        _empresa.Cif.Should().Be(CifNuevo);
    }

    [Fact]
    public async Task El_CIF_de_una_subcontratista_de_un_contrato_con_limites_se_rechaza_sin_guardar()
    {
        var contrato = EditarClienteYSubcontrataCifContratoVinculadoTests.ConSubcontratistaYLimite(_empresa.Id);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifDeSubcontratistaConLimite");
        _unidad.VecesGuardado.Should().Be(0);
        _empresa.Cif.Should().Be(CifActual);
    }

    [Fact]
    public async Task Con_el_contrato_sin_vincular_el_CIF_se_cambia()
    {
        var sinVincular = ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), _empresa.Id, Hoy.AddDays(-30), null, null);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(sinVincular), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
        _empresa.Cif.Should().Be(CifNuevo);
    }

    [Fact]
    public async Task Un_contrato_vinculado_de_otra_Empresa_contratista_no_bloquea()
    {
        var deOtra = ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(-30), null, null);
        deOtra.VincularTenantContratista(Guid.NewGuid());

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(deOtra), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(CifActual)]
    [InlineData(" p1234567d ")]
    public async Task Editar_otros_campos_sin_cambiar_el_CIF_se_permite_sin_preguntar(string cif)
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(EstadoDePrueba.Activo));

        var resultado = await Ejecutar(puerto, cif, razonSocial: "Empresa contratista renombrada");

        resultado.EsExitoso.Should().BeTrue();
        _empresa.RazonSocial.Should().Be("Empresa contratista renombrada");
        puerto.Preguntados.Should().BeEmpty("solo un cambio de CIF consulta los contratos de acceso");
    }

    [Fact]
    public async Task Sin_el_puerto_registrado_cambiar_el_CIF_falla_cerrado()
    {
        var accion = () => Ejecutar(puerto: null, CifNuevo);

        await accion.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IUsoCifEmpresaContratista*");
        _unidad.VecesGuardado.Should().Be(0);
        _empresa.Cif.Should().Be(CifActual);
    }

    [Fact]
    public async Task Sin_el_puerto_registrado_editar_sin_cambiar_el_CIF_sigue_abierto()
    {
        var resultado = await Ejecutar(puerto: null, CifActual, razonSocial: "Empresa contratista renombrada");

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Una_participacion_vinculada_que_no_es_la_primera_tambien_bloquea()
    {
        var contrato = ContratoDeOtraConParticipacionVinculada(out _);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado");
        _unidad.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Una_participacion_vinculada_y_retirada_no_bloquea()
    {
        var contrato = ContratoDeOtraConParticipacionVinculada(out _);
        contrato.RetirarParticipacion(_empresa.Id, Hoy.AddDays(-1), Guid.NewGuid(), DateTime.UtcNow);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
        _empresa.Cif.Should().Be(CifNuevo);
    }

    [Fact]
    public async Task Una_participacion_vinculada_y_dada_de_baja_no_bloquea()
    {
        var contrato = ContratoDeOtraConParticipacionVinculada(out var participacion);
        // Simula una fila eliminada por SQL con el rol propietario: la aplicación no puede producirla.
        typeof(EntidadBase).GetProperty(nameof(EntidadBase.EstaEliminado))!.SetValue(participacion, true);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Un_contrato_vinculado_dado_de_baja_no_bloquea()
    {
        var contrato = ContratoVinculado(EstadoDePrueba.Activo);
        contrato.MarcarComoEliminado(Guid.NewGuid());

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_Empresa_contratista_del_contrato_retirada_bloquea_mientras_el_contrato_siga_vinculado()
    {
        // El vínculo del contrato se hizo por el CIF de su Empresa contratista: retirar su participación no lo deshace.
        var contrato = ContratoVinculado(EstadoDePrueba.Activo);
        contrato.AnadirParticipacion(Guid.NewGuid(), Hoy.AddDays(-10));
        contrato.RetirarParticipacion(_empresa.Id, Hoy.AddDays(-1), Guid.NewGuid(), DateTime.UtcNow);

        var resultado = await Ejecutar(new UsoCifEmpresaContratistaEnMemoria(contrato), CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado");
    }

    [Fact]
    public async Task Fuera_de_la_cartera_no_encuentra_la_Empresa_ni_pregunta_por_sus_contratos()
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(EstadoDePrueba.Activo));
        var fueraDeCartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: []);

        var resultado = await Ejecutar(puerto, CifNuevo, alcance: fueraDeCartera);

        resultado.Error!.Codigo.Should().Be("Empresa.NoEncontrada");
        puerto.Preguntados.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(0);
    }

    // ── La comprobación y el guardado, en la misma transacción bajo bloqueo ──────────

    [Fact]
    public async Task Cambiar_el_CIF_comprueba_y_guarda_bajo_el_bloqueo_de_los_contratos()
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria(
            ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), _empresa.Id, Hoy.AddDays(-30), null, null));
        var guardadoBajoBloqueo = false;
        _unidad.AlGuardar = () => guardadoBajoBloqueo = puerto.DentroDelBloqueo;

        var resultado = await Ejecutar(puerto, CifNuevo);

        resultado.EsExitoso.Should().BeTrue(resultado.Error?.Mensaje);
        puerto.Bloqueadas.Should().Equal([_empresa.Id]);
        puerto.PreguntasSinBloqueo.Should().Be(0, "una comprobación sin bloqueo deja pasar un vínculo concurrente");
        guardadoBajoBloqueo.Should().BeTrue("el guardado va en la misma transacción que la comprobación");
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Sin_cambiar_el_CIF_no_bloquea_ni_abre_transaccion()
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria();

        var resultado = await Ejecutar(puerto, CifActual, razonSocial: "Empresa contratista renombrada");

        resultado.EsExitoso.Should().BeTrue();
        puerto.Bloqueadas.Should().BeEmpty();
        _unidad.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Un_contrato_vinculado_bajo_el_bloqueo_rechaza_y_deshace_sin_guardar()
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria(ContratoVinculado(EstadoDePrueba.Activo));

        var resultado = await Ejecutar(puerto, CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado");
        (puerto.Deshechas, _unidad.VecesGuardado).Should().Be((1, 0));
    }

    /// <summary>Un fallo después de tocar la Empresa, ya bajo el bloqueo, deshace la transacción: no queda el CIF nuevo escrito.</summary>
    [Fact]
    public async Task Un_fallo_despues_de_cambiar_el_CIF_bajo_el_bloqueo_deshace_sin_guardar()
    {
        var puerto = new UsoCifEmpresaContratistaEnMemoria();

        var resultado = await Ejecutar(puerto, CifNuevo, clienteIds: [Guid.NewGuid()]);

        resultado.Error!.Codigo.Should().Be("Empresa.ClienteNoEncontrado");
        (puerto.Deshechas, _unidad.VecesGuardado).Should().Be((1, 0));
    }

    /// <summary>Un contrato que se vincula mientras el cambio de CIF espera el bloqueo: la comprobación, posterior, lo ve.</summary>
    [Fact]
    public async Task Un_vinculo_que_confirma_mientras_se_espera_el_bloqueo_rechaza_el_cambio()
    {
        var contrato = ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), _empresa.Id, Hoy.AddDays(-30), null, null);
        var puerto = new UsoCifEmpresaContratistaEnMemoria(contrato) { AlBloquear = () => contrato.VincularTenantContratista(Guid.NewGuid()) };

        var resultado = await Ejecutar(puerto, CifNuevo);

        resultado.Error!.Codigo.Should().Be("Empresa.CifConContratoVinculado");
        _unidad.VecesGuardado.Should().Be(0);
    }

    /// <summary>
    /// Issue #2118: la Asignación de Cartera que dejaba ver la Empresa se revoca mientras el cambio de CIF espera el bloqueo;
    /// bajo él se vuelve a comprobar y la Empresa ya no se encuentra. No se guarda nada.
    /// </summary>
    [Fact]
    public async Task Una_Asignacion_de_Cartera_revocada_mientras_se_espera_el_bloqueo_no_deja_cambiar_el_CIF()
    {
        List<Guid> cartera = [_empresa.Id];
        var puerto = new UsoCifEmpresaContratistaEnMemoria { AlBloquear = cartera.Clear };

        var resultado = await Ejecutar(puerto, CifNuevo,
            alcance: new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsParaGestion: cartera));

        resultado.Error!.Codigo.Should().Be("Empresa.NoEncontrada");
        (puerto.Deshechas, _unidad.VecesGuardado).Should().Be((1, 0));
    }

    private Task<Result> Ejecutar(
        IUsoCifEmpresaContratista? puerto, string cif, string razonSocial = "Empresa contratista",
        AlcanceDatosServiceFalso? alcance = null, List<Guid>? clienteIds = null) =>
        new EditarEmpresaCommandHandler(_repo, new RelacionesVacias(), new Documentos.EmpresasQueryContextFalso(), null!,
                alcance ?? new AlcanceDatosServiceFalso(), _unidad, new TenantActualFijo(Guid.NewGuid()),
                OutboundCerradoTenantTecFijo.Abierto(), puerto)
            .Handle(new EditarEmpresaCommand(_empresa.Id, razonSocial, cif, clienteIds ?? [], Version: _empresa.Version), default);

    /// <summary>Un contrato de acceso de <see cref="_empresa"/>, vinculado y llevado a <paramref name="estado"/>.</summary>
    private ContratoAcceso ContratoVinculado(EstadoDePrueba estado)
    {
        // Un Cancelado no ha empezado: su inicio va en el futuro.
        var inicio = estado == EstadoDePrueba.Cancelado ? Hoy.AddDays(10) : Hoy.AddDays(-30);
        var pendiente = estado is EstadoDePrueba.PendienteDeConfirmar or EstadoDePrueba.PendienteConCierreRealDeLaVersionAnterior
            or EstadoDePrueba.Rechazado;
        var contrato = ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), _empresa.Id, inicio, null, null,
            pendienteDeConfirmar: pendiente);
        contrato.VincularTenantContratista(Guid.NewGuid());

        switch (estado)
        {
            case EstadoDePrueba.Suspendido:
                contrato.Suspender();
                break;
            case EstadoDePrueba.Finalizado:
                contrato.Finalizar(Hoy.AddDays(-1));
                break;
            case EstadoDePrueba.FinalizadoPorCierreRealDeLaVersionAnterior:
                // El Cerrar de la versión anterior a B-05 escribe el cierre real y deja el estado en Activo.
                EscribirCierreRealDeLaVersionAnterior(contrato);
                contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
                break;
            case EstadoDePrueba.SuspendidoConCierreRealDeLaVersionAnterior:
                contrato.Suspender();
                EscribirCierreRealDeLaVersionAnterior(contrato);
                contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.Finalizado);
                break;
            case EstadoDePrueba.PendienteConCierreRealDeLaVersionAnterior:
                // Aquí difieren EstadoEfectivo (sigue Pendiente de confirmar: bloquea) y EstaAbierto (ya no).
                EscribirCierreRealDeLaVersionAnterior(contrato);
                contrato.EstadoEfectivo.Should().Be(EstadoContratoAcceso.PendienteDeConfirmar);
                contrato.EstaAbierto.Should().BeFalse();
                break;
            case EstadoDePrueba.Cancelado:
                contrato.Cancelar(Hoy, tieneActividad: false);
                break;
            case EstadoDePrueba.Rechazado:
                contrato.RechazarPorTenantContratista();
                break;
        }

        return contrato;
    }

    // El Cerrar de la versión anterior a B-05 escribe el cierre real sin tocar la columna Estado.
    private static void EscribirCierreRealDeLaVersionAnterior(ContratoAcceso contrato) =>
        typeof(ContratoAcceso).GetProperty(nameof(ContratoAcceso.FechaCierreReal))!.SetValue(contrato, Hoy.AddDays(-1));

    /// <summary>
    /// Un contrato de otra Empresa contratista, sin vincular, en el que <see cref="_empresa"/> entra con una segunda
    /// participación vinculada. El dominio solo refleja el vínculo en las participaciones de la primera Empresa contratista,
    /// así que aquí se escribe a mano: es el caso que el puerto tiene que ver cuando exista el comando que lo escriba.
    /// </summary>
    private ContratoAcceso ContratoDeOtraConParticipacionVinculada(out ParticipacionContratoAcceso participacion)
    {
        var contrato = ContratoAcceso.Crear(_clienteEmpresarialId, Guid.NewGuid(), Guid.NewGuid(), Hoy.AddDays(-30), null, null);
        participacion = contrato.AnadirParticipacion(_empresa.Id, Hoy.AddDays(-10));
        typeof(ParticipacionContratoAcceso).GetProperty(nameof(ParticipacionContratoAcceso.TenantContratistaId))!
            .SetValue(participacion, Guid.NewGuid());
        contrato.TenantContratistaId.Should().BeNull("el bloqueo tiene que venir de la participación, no del contrato");
        return contrato;
    }

    private sealed class RelacionesVacias : IRelacionEmpresarialRepository
    {
        public void Agregar(RelacionEmpresarial relacion) => throw new NotImplementedException();
        public Task<ContrapartesVigentes> ObtenerContrapartesVigentesAsync(Guid proveedoraId, CancellationToken cancellationToken = default) => Task.FromResult(ContrapartesVigentes.Vacias);
        public Task<bool> AgregarSiNoVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, Guid? enmarcadaEnId = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> CerrarVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RelacionEmpresarial?> ObtenerVigentePorParAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Guid?> ObtenerCandidatoUnicoParaEnmarcarAsync(IReadOnlyCollection<Guid> empresaIdsCandidatas, Guid clienteId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> CreariaUnCicloAsync(Guid relacionId, Guid propuestaEnmarcadaEnId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
