using CaeManager.Application.Clientes.Commands.CrearCliente;
using CaeManager.Application.Clientes.Commands.EditarCliente;
using CaeManager.Application.Common;
using CaeManager.Application.Clientes;
using CaeManager.Application.Empresas;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.Empresas.Commands.EditarEmpresa;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Subcontratas.Commands.EditarSubcontrata;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Tests.Empresas;

public class DuplicadosCifEmpresaTests
{
    public static TheoryData<string> Comandos => new()
    {
        "CrearCliente", "EditarCliente", "CrearEmpresa", "EditarEmpresa", "CrearSubcontrata", "EditarSubcontrata"
    };

    [Theory]
    [InlineData("CrearCliente")]
    [InlineData("CrearEmpresa")]
    [InlineData("CrearSubcontrata")]
    public async Task Alta_con_Cif_duplicado_solo_distingue_la_baja_dentro_del_ambito_efectivo(string comando)
    {
        var (repo, propia) = Preparar();
        var existente = new Empresa("Organización reservada", "B12345674");
        repo.Agregar(existente);
        var uow = new UnitOfWorkFalso();
        var fuera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [propia.Id]);
        var dentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [existente.Id]);

        var activaFuera = await Ejecutar(comando, repo, propia, uow, " b12345674 ", fuera);
        var activaDentro = await Ejecutar(comando, repo, propia, uow, " b12345674 ", dentro);
        existente.MarcarComoEliminado(Guid.NewGuid());
        var bajaFuera = await Ejecutar(comando, repo, propia, uow, " b12345674 ", fuera);
        var bajaDentro = await Ejecutar(comando, repo, propia, uow, " b12345674 ", dentro);

        var prefijo = comando["Crear".Length..];
        AfirmarCifDuplicado(activaFuera, prefijo);
        AfirmarCifDuplicado(bajaFuera, prefijo);
        AfirmarCifDuplicado(activaDentro, prefijo);
        bajaFuera.Should().BeOfType<Result<Guid>>();
        bajaDentro.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        bajaDentro.Error.Mensaje.Should().Contain("Restáurala");
        uow.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Cif_de_baja_se_rechaza_con_instruccion_de_restaurar(string comando)
    {
        var (repo, propia) = Preparar();
        var baja = new Empresa("Empresa dada de baja", "B12345674");
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        var uow = new UnitOfWorkFalso();

        var resultado = await Ejecutar(comando, repo, propia, uow, " b12345674 ");

        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        resultado.Error.Mensaje.Should().Contain("Restáurala");
        baja.EstaEliminado.Should().BeTrue();
        uow.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Mayusculas_y_espacios_se_comparan_como_el_valor_que_se_persistira(string comando)
    {
        var (repo, propia) = Preparar();
        repo.Agregar(new Empresa("Otra empresa", "B12345674"));
        var uow = new UnitOfWorkFalso();

        var resultado = await Ejecutar(comando, repo, propia, uow, " b12345674 ");

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().EndWith(".CifDuplicado");
        uow.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Cif_de_otro_Tenant_propietario_no_cuenta(string comando)
    {
        var (repo, propia) = Preparar();
        var ajena = new Empresa("Empresa ajena", "B12345674");
        typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(ajena, Guid.NewGuid());
        ajena.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(ajena);
        var uow = new UnitOfWorkFalso();

        var resultado = await Ejecutar(comando, repo, propia, uow, "b12345674");

        resultado.EsExitoso.Should().BeTrue();
        uow.VecesGuardado.Should().Be(1);
    }

    [Theory]
    [InlineData("EditarCliente")]
    [InlineData("EditarEmpresa")]
    [InlineData("EditarSubcontrata")]
    public async Task Editar_con_su_propio_Cif_no_es_duplicado(string comando)
    {
        var (repo, propia) = Preparar();
        var resultado = await Ejecutar(comando, repo, propia, new UnitOfWorkFalso(), " p1234567d ");
        resultado.EsExitoso.Should().BeTrue();
    }

    private static (EmpresaRepositorioFalso, Empresa) Preparar()
    {
        var repo = new EmpresaRepositorioFalso();
        var propia = Empresa.CrearComoCliente("Identidad original", "P1234567D", false, null, null);
        repo.Agregar(propia);
        return (repo, propia);
    }

    private static async Task<Result> Ejecutar(string comando, EmpresaRepositorioFalso repo, Empresa empresa,
        UnitOfWorkFalso uow, string cif, IAlcanceDatosService? ambito = null)
    {
        var contexto = new CaeManager.Application.Tests.Documentos.EmpresasQueryContextFalso();
        var alcance = ambito ?? new AlcanceDatosServiceFalso();
        var relaciones = new RelacionesVacias();
        return comando switch
        {
            "CrearCliente" => await TraducirAltaAsync(new CrearClienteCommandHandler(repo, uow, new CurrentUserServiceFalso(),
                new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
                new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false))),
                new CrearClienteCommand("Nueva identidad", cif, false, null, "43.21", "No tiene SPA"), alcance),
            "EditarCliente" => await new EditarClienteCommandHandler(repo, alcance, uow, new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarClienteCommand(empresa.Id, "Nueva identidad", cif, false, null, empresa.Version), default),
            "CrearEmpresa" => await TraducirAltaAsync(
                new CrearEmpresaCommandHandler(repo, relaciones, contexto, alcance, uow, LimitesDePrueba.SinEmpresaPropia()),
                new CrearEmpresaCommand("Nueva identidad", cif, []), alcance),
            "EditarEmpresa" => await new EditarEmpresaCommandHandler(repo, relaciones, contexto, null!, alcance, uow,
                    new Configuracion.TenantActualFijo(Guid.NewGuid()), Comercial.OutboundCerradoTenantTecFijo.Abierto(),
                    new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarEmpresaCommand(empresa.Id, "Nueva identidad", cif, [], Version: empresa.Version), default),
            "CrearSubcontrata" => await TraducirAltaAsync(new CrearSubcontrataCommandHandler(repo, relaciones, contexto, alcance, uow),
                new CrearSubcontrataCommand("Nueva identidad", cif, [], []), alcance),
            "EditarSubcontrata" => await new EditarSubcontrataCommandHandler(repo, relaciones, contexto, null!, alcance, uow,
                    new Configuracion.TenantActualFijo(Guid.NewGuid()), Comercial.OutboundCerradoTenantTecFijo.Abierto(), new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarSubcontrataCommand(empresa.Id, "Nueva identidad", cif, [], [], empresa.Version), default),
            _ => throw new ArgumentOutOfRangeException(nameof(comando))
        };
    }

    internal static async Task<Result<Guid>> TraducirAltaAsync<TComando>(IRequestHandler<TComando, Result<Guid>> handler,
        TComando comando, IAlcanceDatosService alcance) where TComando : IRequest<Result<Guid>>
    {
        using var proveedor = new ServiceCollection().AddSingleton(alcance).BuildServiceProvider();
        return await new DuplicadosEmpresaBehavior<TComando, Result<Guid>>(proveedor)
            .Handle(comando, ct => handler.Handle(comando, ct), default);
    }

    private static void AfirmarCifDuplicado(Result resultado, string prefijo)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(prefijo + ".CifDuplicado");
        resultado.Error.Mensaje.Should().Be("Ya existe una empresa con este CIF.");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Importacion_rechaza_bajas_del_Tenant_propietario_y_no_las_ajenas(bool otroTenant, bool reemplazar)
    {
        var repo = new EmpresaRepositorioFalso();
        var baja = Empresa.CrearComoCliente("Baja", "B12345674", false, null, null);
        baja.MarcarComoEliminado(Guid.NewGuid());
        if (otroTenant)
            typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(baja, Guid.NewGuid());
        repo.Agregar(baja);
        var uow = new UnitOfWorkFalso();
        var resultado = await Importar(repo, uow, reemplazar);
        resultado.EsExitoso.Should().Be(otroTenant);
        if (!otroTenant)
        {
            resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
            resultado.Error.Mensaje.Should().Contain("B12345674");
        }
        else
            resultado.Valor.ClientesCreados.Should().Be(1);
        uow.VecesGuardado.Should().Be(otroTenant ? 1 : 0);
        baja.EstaEliminado.Should().BeTrue();
    }

    [Fact]
    public async Task Importacion_fusiona_Cif_activo_con_mayusculas_distintas_y_espacios()
    {
        var repo = new EmpresaRepositorioFalso();
        repo.Agregar(Empresa.CrearComoCliente("Existente", "B12345674", false, null, null));
        var resultado = await Importar(repo, new UnitOfWorkFalso(), false);
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.ClientesCreados.Should().Be(0);
        repo.Empresas.Should().ContainSingle();
    }

    private static Task<Result<ResultadoImportacionCombinadaDto>> Importar(EmpresaRepositorioFalso repo, UnitOfWorkFalso uow, bool reemplazar)
    {
        var contexto = new CaeManager.Application.Tests.Documentos.EmpresasQueryContextFalso();
        contexto.ListaEmpresas.AddRange(repo.Empresas.Where(e => e.TenantId == repo.TenantPropietarioId && !e.EstaEliminado));
        var handler = new EjecutarImportacionCombinadaCommandHandler(repo, new RelacionesVacias(),
            new CaeManager.Application.Tests.Centros.CentroRepositorioFalso(),
            new CaeManager.Application.Tests.Trabajadores.TrabajadorRepositorioFalso(),
            new CaeManager.Application.Tests.Plantillas.CentrosQueryContextFalso(), contexto,
            new CaeManager.Application.Tests.Plantillas.TrabajadoresQueryContextFalso(),
            new CaeManager.Application.Tests.Importacion.OperacionImportacionSobreUnitOfWorkFalso(uow), new AdministracionPermitida(),
            new CaeManager.Application.Tests.Clientes.AlcanceDatosServiceFalso(), CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia(),
            new CaeManager.Application.Centros.RequisitosMinimosDeCentro(new CaeManager.Application.Tests.TiposDocumento.TiposDocumentoQueryContextFalso(), new CaeManager.Application.Tests.TiposDocumento.TipoDocumentoCentroRepositorioFalso()),
            new CaeManager.Application.RelacionesEmpresariales.GuardDeCierreDeArista(new CaeManager.Application.Tests.Plantillas.CentrosQueryContextFalso(), new CaeManager.Application.Tests.Reportes.AsignacionesQueryContextFalso(), new CaeManager.Application.Tests.Plantillas.TrabajadoresQueryContextFalso()));
        return handler.Handle(new EjecutarImportacionCombinadaCommand(
            new PlanImportacionCombinadaDto(Guid.NewGuid(),
                [new("Importada", " b12345674 ", false, false, Cnae: "43.21", OrganizacionSpa: DatosAltaContraparte.SinSpa)],
                [], [], [], [], []), reemplazar), default);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Carrera_relee_el_ambito_efectivo_antes_de_detallar_el_Cif(bool baja, bool revocar)
    {
        var repo = new EmpresaRepositorioFalso();
        var existente = new Empresa("Ganadora", "B12345674");
        if (baja)
            existente.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(existente);
        var alcance = new AlcanceMemoizadoRevocableFalso(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [existente.Id]));
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton<IAlcanceDatosService>(alcance).AddSingleton<IInvalidadorAlcance>(alcance).BuildServiceProvider();
        var behavior = new DuplicadosEmpresaBehavior<CrearEmpresaCommand, Result<Guid>>(proveedor);
        var resultado = await behavior.Handle(new CrearEmpresaCommand("Nueva", "B12345674", []),
            async ct =>
            {
                (await alcance.ObtenerEmpresaIdsVisiblesAsync(ct)).Should().Contain(existente.Id);
                if (revocar)
                    alcance.Revocar();
                throw new CifEmpresaDuplicadoException("B12345674", new InvalidOperationException());
            }, default);
        if (baja && !revocar)
            resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        else
            AfirmarCifDuplicado(resultado, "Empresa");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Carrera_de_Cif_en_Cliente_empresarial_y_Subcontrata_respeta_el_ambito_efectivo(bool baja, bool visible)
    {
        var repo = new EmpresaRepositorioFalso();
        var ganadora = new Empresa("Ganadora", "B12345674");
        if (baja)
            ganadora.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(ganadora);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: visible ? [ganadora.Id] : []);
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton<IAlcanceDatosService>(alcance).BuildServiceProvider();
        var carrera = new CifEmpresaDuplicadoException("B12345674", new InvalidOperationException());

        var cliente = await new DuplicadosEmpresaBehavior<CrearClienteCommand, Result<Guid>>(proveedor)
            .Handle(new CrearClienteCommand("Nueva", "B12345674", false, null, "43.21", "No tiene SPA"), _ => throw carrera, default);
        var subcontrata = await new DuplicadosEmpresaBehavior<CrearSubcontrataCommand, Result<Guid>>(proveedor)
            .Handle(new CrearSubcontrataCommand("Nueva", "B12345674", [], []), _ => throw carrera, default);

        if (baja && visible)
        {
            cliente.Error.Codigo.Should().Be("Empresa.CifDeBaja");
            subcontrata.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        }
        else
        {
            AfirmarCifDuplicado(cliente, "Cliente");
            AfirmarCifDuplicado(subcontrata, "Subcontrata");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carrera_con_varias_candidatas_solo_detalla_una_baja_visible(bool segundaVisible)
    {
        var repo = new EmpresaRepositorioFalso();
        var primera = new Empresa("Primera candidata", "B12345674");
        var segunda = new Empresa("Segunda candidata", "P1234567D");
        primera.MarcarComoEliminado(Guid.NewGuid());
        segunda.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(primera);
        repo.Agregar(segunda);
        var alcance = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: segundaVisible ? [segunda.Id] : []);
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton<IAlcanceDatosService>(alcance).BuildServiceProvider();
        var behavior = new DuplicadosEmpresaBehavior<CrearSubcontrataCommand, Result<Guid>>(proveedor);

        var resultado = await behavior.Handle(new CrearSubcontrataCommand("Nueva", "B12345674", [], []),
            _ => throw new CifEmpresaDuplicadoException(["B12345674", "P1234567D"], new InvalidOperationException()), default);

        if (segundaVisible)
        {
            resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
            resultado.Error.Mensaje.Should().Contain("Restáurala");
        }
        else
            AfirmarCifDuplicado(resultado, "Subcontrata");
    }

    [Fact]
    public async Task Sin_choque_el_behavior_no_resuelve_el_repositorio()
    {
        // MediatR construye el behavior para toda petición; un contenedor sin
        // IEmpresaRepository (los mínimos de integración) no debe romperse.
        var behavior = new DuplicadosEmpresaBehavior<CrearEmpresaCommand, Result<Guid>>(
            new ServiceCollection().BuildServiceProvider());
        var resultado = await behavior.Handle(new CrearEmpresaCommand("Nueva", "B12345674", []),
            _ => Task.FromResult(Result.Exito(Guid.Empty)), default);
        resultado.EsExitoso.Should().BeTrue();
    }

    private sealed class AdministracionPermitida : IAutorizacionEscrituraEfectiva
    {
        public Task<bool> EsActoDeAdministradorAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<AutoridadCargaMasiva> ObtenerAutoridadCargaMasivaAsync(CancellationToken cancellationToken = default) => Task.FromResult(AutoridadCargaMasiva.Total);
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
