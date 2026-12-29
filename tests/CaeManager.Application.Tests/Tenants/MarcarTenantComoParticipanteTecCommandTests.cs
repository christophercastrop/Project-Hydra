using CaeManager.Application.Common;
using CaeManager.Application.Plataforma;
using CaeManager.Application.Tenants.Commands.MarcarParticipanteTec;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Plataforma;
using CaeManager.Domain.Tenants;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Tenants;

/// <summary>
/// D3: <see cref="MarcarTenantComoParticipanteTecCommand"/>, el único escritor de producción de <c>Tenants.EsParticipanteTec</c>
/// (el otro escritor es la siembra de demostración <c>ParticipanteTecDemoSeeder</c>, con la identidad de bootstrap). Solo
/// una Sesión Privilegiada de Aprovisionamiento sobre el Tenant activo, sin impersonación, lo pone; cualquier otra
/// combinación se deniega sin leer ni guardar. DN-1 (2026-12-05): el comando exige el CIF del Tenant propietario y lo
/// declara en la misma transacción que la marca; si el CIF ya consta, falla y la transacción se deshace. Que la base solo
/// deje escribir la columna y la fila del CIF a <c>cae_app_aprovisionamiento</c>, que el rechazo no deje la marca y que la
/// declaración quede auditada lo prueba <c>LimiteTenantTecBajoRuntimeTests</c> en integración.
/// </summary>
public class MarcarTenantComoParticipanteTecCommandTests
{
    private const string CifValido = "B12345674";

    private readonly Tenant _tenant = new("Tenant TEC de prueba");
    private readonly TransaccionDeComandoFalsa _transaccion = new();
    private readonly CifsFalsos _cifs;

    public MarcarTenantComoParticipanteTecCommandTests() => _cifs = new CifsFalsos(_tenant);

    private static SesionPrivilegiadaActiva Sesion(CapacidadPrivilegio capacidad, Guid tenantObjetivo) =>
        new(Guid.NewGuid(), Guid.NewGuid(), tenantObjetivo, capacidad, null);

    private Task<Result> Ejecutar(
        SesionPrivilegiadaActiva? sesion, Guid? tenantActivo, TenantsFalsos? tenants = null, string cif = CifValido) =>
        new MarcarTenantComoParticipanteTecCommandHandler(
                new TenantActivo(tenantActivo), new SesionFija(sesion), tenants ?? new TenantsFalsos(_tenant), _cifs, _transaccion)
            .Handle(new MarcarTenantComoParticipanteTecCommand(cif), CancellationToken.None);

    [Fact]
    public async Task Con_la_sesion_de_Aprovisionamiento_sobre_el_Tenant_activo_lo_marca_y_declara_el_CIF()
    {
        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id, cif: " b-1234567-4 ");

        resultado.EsExitoso.Should().BeTrue();
        _tenant.EsParticipanteTec.Should().BeTrue();
        _cifs.Declarados.Should().ContainSingle().Which.Should().BeEquivalentTo(new { TenantId = _tenant.Id, Cif = CifValido },
            "el CIF se declara del Tenant de la sesión y normalizado");
        _cifs.MarcadoAlGuardar.Should().BeTrue("la marca va en el mismo guardado que el CIF");
        _transaccion.Ejecutadas.Should().Be(1);
        _transaccion.Confirmadas.Should().Be(1);
    }

    [Fact]
    public async Task Un_CIF_ajeno_se_rechaza_antes_de_marcar_o_intentar_guardar()
    {
        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id, cif: "B10380194");

        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifNoCoincideConEmpresaPropia.Codigo);
        _tenant.EsParticipanteTec.Should().BeFalse();
        _cifs.Declarados.Should().BeEmpty();
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Fact]
    public async Task Un_Tenant_ya_marcado_sin_CIF_recibe_el_CIF()
    {
        _tenant.MarcarComoParticipanteTec();

        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id);

        resultado.EsExitoso.Should().BeTrue();
        _cifs.Declarados.Should().ContainSingle().Which.TenantId.Should().Be(_tenant.Id);
    }

    [Theory]
    [InlineData(ResultadoDeclaracionCifPropietario.CifYaDeclarado, "ParticipanteTec.CifYaDeclarado")]
    [InlineData(ResultadoDeclaracionCifPropietario.TenantConCifDeclarado, "ParticipanteTec.CifYaDeclaradoEnLaOrganizacion")]
    public async Task Si_la_base_rechaza_el_CIF_falla_y_la_transaccion_se_deshace(
        ResultadoDeclaracionCifPropietario rechazo, string codigo)
    {
        _cifs.Responder = rechazo;

        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id);

        resultado.Error!.Codigo.Should().Be(codigo);
        _transaccion.Deshechas.Should().Be(1, "la marca y el CIF se deshacen juntos: no se guarda nada");
        _transaccion.Confirmadas.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("B12345675")]
    [InlineData("NO-ES-UN-CIF")]
    public async Task Un_CIF_no_valido_no_marca_ni_lee(string cif)
    {
        var tenants = new TenantsFalsos(_tenant);

        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id, tenants, cif);

        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.CifNoValido.Codigo);
        tenants.Lecturas.Should().Be(0);
        _tenant.EsParticipanteTec.Should().BeFalse();
        _cifs.Declarados.Should().BeEmpty();
        _transaccion.Ejecutadas.Should().Be(0);
    }

    [Theory]
    [InlineData(CifValido, true)]
    [InlineData("12345678Z", true)]
    [InlineData("", false)]
    [InlineData("B12345675", false)]
    public void El_validador_exige_un_CIF_valido(string cif, bool valido)
    {
        new MarcarTenantComoParticipanteTecCommandValidator().Validate(new MarcarTenantComoParticipanteTecCommand(cif))
            .IsValid.Should().Be(valido);
    }

    public static TheoryData<CapacidadPrivilegio> OtrasCapacidades()
    {
        var datos = new TheoryData<CapacidadPrivilegio>();
        foreach (var capacidad in Enum.GetValues<CapacidadPrivilegio>().Where(c => c != CapacidadPrivilegio.Aprovisionamiento))
            datos.Add(capacidad);
        return datos;
    }

    [Theory]
    [MemberData(nameof(OtrasCapacidades))]
    public async Task Otra_capacidad_no_marca(CapacidadPrivilegio capacidad)
    {
        await DebeDenegar(Sesion(capacidad, _tenant.Id), _tenant.Id);
    }

    [Fact]
    public async Task Sin_Sesion_Privilegiada_no_marca_aunque_el_rol_pueda_escribir()
    {
        await DebeDenegar(null, _tenant.Id);
    }

    [Fact]
    public async Task La_sesion_sobre_otro_Tenant_no_marca_el_activo()
    {
        await DebeDenegar(Sesion(CapacidadPrivilegio.Aprovisionamiento, Guid.NewGuid()), _tenant.Id);
    }

    [Fact]
    public async Task Bajo_impersonacion_no_marca()
    {
        await DebeDenegar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id) with { UsuarioSimuladoId = Guid.NewGuid() },
            _tenant.Id);
    }

    [Fact]
    public async Task Sin_Tenant_activo_no_marca()
    {
        await DebeDenegar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), null);
    }

    [Fact]
    public async Task Un_Tenant_que_ya_no_esta_no_se_marca()
    {
        var inexistente = Guid.NewGuid();
        var tenants = new TenantsFalsos(_tenant);

        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, inexistente), inexistente, tenants);

        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.NoAutorizado.Codigo);
        _cifs.Declarados.Should().BeEmpty();
    }

    [Fact]
    public async Task Si_la_fila_cargada_no_es_la_del_Tenant_de_la_elevacion_no_se_marca()
    {
        // Tenants no tiene RLS y el GRANT por columna no limita la fila: si la lectura devolviera otro Tenant que el de
        // la Sesión Privilegiada, el handler no lo marca ni declara su CIF. Una coordenada de contexto no es autoridad.
        var otro = new Tenant("Otro Tenant de prueba");
        var tenants = new TenantsFalsos(otro, devolverSiempre: true);

        var resultado = await Ejecutar(Sesion(CapacidadPrivilegio.Aprovisionamiento, _tenant.Id), _tenant.Id, tenants);

        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.NoAutorizado.Codigo);
        otro.EsParticipanteTec.Should().BeFalse();
        _cifs.Declarados.Should().BeEmpty();
    }

    [Fact]
    public void Es_un_comando_de_aprovisionamiento()
    {
        typeof(IComandoDeAprovisionamiento).IsAssignableFrom(typeof(MarcarTenantComoParticipanteTecCommand)).Should().BeTrue(
            "solo cae_app_aprovisionamiento puede actualizar la columna EsParticipanteTec e insertar el CIF del Tenant");
    }

    private async Task DebeDenegar(SesionPrivilegiadaActiva? sesion, Guid? tenantActivo)
    {
        var tenants = new TenantsFalsos(_tenant);
        var resultado = await Ejecutar(sesion, tenantActivo, tenants);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error!.Codigo.Should().Be(ErroresMarcarParticipanteTec.NoAutorizado.Codigo);
        tenants.Lecturas.Should().Be(0, "la autoridad va antes que cualquier lectura");
        _tenant.EsParticipanteTec.Should().BeFalse();
        _cifs.Declarados.Should().BeEmpty();
        _transaccion.Ejecutadas.Should().Be(0);
    }

    private sealed class TenantActivo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class SesionFija(SesionPrivilegiadaActiva? sesion) : ISesionPrivilegiadaActual
    {
        public Task<SesionPrivilegiadaActiva?> ObtenerAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(sesion);

        // El handler corre bajo cae_app_aprovisionamiento, que no lee SesionesPrivilegiadas: no revalida.
        public Task<SesionPrivilegiadaActiva?> RevalidarAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("El handler no revalida: la conexión elevada no lee SesionesPrivilegiadas.");
    }

    private sealed class TenantsFalsos(Tenant tenant, bool devolverSiempre = false) : ITenantRepository
    {
        public int Lecturas { get; private set; }

        public Task<bool> ExisteConNombreAsync(string nombre, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Tenant?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Lecturas++;
            return Task.FromResult(devolverSiempre || id == tenant.Id ? tenant : null);
        }

        public Task<bool> PodriaUsarLogoAsync(Guid id, string clave, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Agregar(Tenant nuevo) => throw new NotSupportedException();
    }

    /// <summary>Anota lo declarado y si el Tenant observado ya llevaba la marca en el momento del guardado.</summary>
    private sealed class CifsFalsos(Tenant observado) : ICifPropietarioTenantRepository
    {
        public List<CifPropietarioTenant> Declarados { get; } = [];

        public ResultadoDeclaracionCifPropietario Responder { get; set; } = ResultadoDeclaracionCifPropietario.Declarado;

        public bool? MarcadoAlGuardar { get; private set; }

        public Task<bool> CoincideConEmpresaPropiaAsync(CifPropietarioTenant declaracion, CancellationToken cancellationToken = default) =>
            Task.FromResult(declaracion.TenantId == observado.Id && declaracion.Cif == CifValido);

        public Task<ResultadoDeclaracionCifPropietario> GuardarDeclarandoAsync(
            CifPropietarioTenant cif, CancellationToken cancellationToken = default)
        {
            Declarados.Add(cif);
            MarcadoAlGuardar = observado.EsParticipanteTec;
            return Task.FromResult(Responder);
        }
    }
}
