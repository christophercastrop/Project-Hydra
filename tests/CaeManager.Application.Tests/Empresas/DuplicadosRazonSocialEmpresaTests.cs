using System.Globalization;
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
using CaeManager.Application.Tests.Operaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Application.Tests.Empresas;

public class DuplicadosRazonSocialEmpresaTests
{
    public static TheoryData<string> Comandos => new()
    {
        "CrearCliente", "EditarCliente", "CrearEmpresa", "EditarEmpresa", "CrearSubcontrata", "EditarSubcontrata"
    };

    [Theory]
    [InlineData("CrearCliente")]
    [InlineData("CrearEmpresa")]
    [InlineData("CrearSubcontrata")]
    public async Task Alta_con_razon_social_duplicada_solo_da_detalle_dentro_del_ambito_efectivo(string comando)
    {
        var (repo, propia) = Preparar();
        var existente = Empresa.CrearComoSubcontrata("Identidad reservada", null, "Gestionada");
        repo.Agregar(existente);
        var uow = new UnitOfWorkFalso();
        var fuera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [propia.Id]);
        var dentro = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, subcontrataIdsVisibles: [existente.Id]);

        foreach (var razonSocial in new[] { "IDENTIDAD RESERVADA", " Identidad reservada " })
        {
            AfirmarRazonSocialDuplicada(await Ejecutar(comando, repo, propia, uow, razonSocial, fuera), Prefijo(comando));
            var activaDentro = await Ejecutar(comando, repo, propia, uow, razonSocial, dentro);
            AfirmarRazonSocialDuplicada(activaDentro, Prefijo(comando));
        }

        existente.MarcarComoEliminado(Guid.NewGuid());
        var bajaFuera = await Ejecutar(comando, repo, propia, uow, " Identidad reservada ", fuera);
        AfirmarRazonSocialDuplicada(bajaFuera, Prefijo(comando));
        bajaFuera.Should().BeOfType<Result<Guid>>();
        var dentroDeGestion = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [propia.Id],
            subcontrataIdsParaGestion: [], subcontrataIdsEliminadasParaGestion: [existente.Id]);
        (await dentroDeGestion.SubcontrataParaGestionVisibleAsync(existente.Id)).Should().BeFalse();
        var bajaDentro = await Ejecutar(comando, repo, propia, uow, " Identidad reservada ", dentroDeGestion);
        bajaDentro.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
        bajaDentro.Error.Mensaje.Should().Contain("Restáurala");
        uow.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Varias_coincidencias_activas_por_razon_social_no_consultan_el_ambito()
    {
        var (repo, _) = Preparar();
        repo.Agregar(new Empresa("IDENTIDAD RESERVADA"));
        repo.Agregar(Empresa.CrearComoCliente("Identidad reservada", "X1234567L", false, null, null));
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton<IAlcanceDatosService>(_ => throw new InvalidOperationException("Se consultó el ámbito efectivo."))
            .BuildServiceProvider();
        var comando = new CrearSubcontrataCommand("Identidad Reservada", "B12345674", [], []);
        var behavior = new DuplicadosEmpresaBehavior<CrearSubcontrataCommand, Result<Guid>>(proveedor);

        var comprobacionPrevia = await behavior.Handle(comando, async ct =>
            (await DuplicadosEmpresa.ComprobarAltaAsync(repo, comando.RazonSocial, comando.Cif, "Subcontrata", ct))!, default);
        AfirmarRazonSocialDuplicada(comprobacionPrevia, "Subcontrata");

        var carrera = new DatoEmpresaDuplicadoException(["IDENTIDAD RESERVADA", "Identidad reservada"], true, new InvalidOperationException());
        var posterior = await behavior.Handle(comando, _ => throw carrera, default);
        AfirmarRazonSocialDuplicada(posterior, "Subcontrata");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Alta_con_ambito_del_Tenant_entero_detalla_la_baja_del_Cliente_empresarial(bool esRazonSocial)
    {
        var (repo, propia) = Preparar();
        var baja = Empresa.CrearComoCliente("Identidad reservada", "B12345674", false, null, null);
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        IAlcanceDatosService alcance = new AlcanceDelTenantEntero();
        (await alcance.TieneAccesoTotalAsync()).Should().BeFalse();
        (await alcance.ClienteVisibleAsync(baja.Id)).Should().BeFalse();

        var uow = new UnitOfWorkFalso();
        var resultado = await Ejecutar("CrearCliente", repo, propia, uow,
            esRazonSocial ? baja.RazonSocial : "Identidad nueva", alcance);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(esRazonSocial ? "Empresa.RazonSocialDeBaja" : "Empresa.CifDeBaja");
        resultado.Error.Mensaje.Should().Contain("Restáurala");
        uow.VecesGuardado.Should().Be(0);
    }

    private sealed class AlcanceDelTenantEntero() : AlcanceDatosServiceFalso(tieneAccesoTotal: false), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private static void AfirmarRazonSocialDuplicada(Result resultado, string prefijo)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(prefijo + ".RazonSocialDuplicada");
        resultado.Error.Mensaje.Should().Be("Ya existe una empresa con esta razón social.");
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Razon_social_de_baja_se_rechaza_y_recorta_espacios(string comando)
    {
        var (repo, propia) = Preparar();
        var baja = new Empresa("Identidad reservada");
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        var uow = new UnitOfWorkFalso();
        var resultado = await Ejecutar(comando, repo, propia, uow, " Identidad reservada ");
        resultado.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
        resultado.Error.Mensaje.Should().Contain("Restáurala");
        baja.EstaEliminado.Should().BeTrue();
        uow.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Baja_con_otras_mayusculas_no_colisiona(string comando)
    {
        // El índice compara el valor exacto: «IDENTIDAD RESERVADA» dada de baja no ocupa «Identidad reservada».
        var (repo, propia) = Preparar();
        var baja = new Empresa("IDENTIDAD RESERVADA");
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        var resultado = await Ejecutar(comando, repo, propia, new UnitOfWorkFalso(), "Identidad reservada");
        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Activa_con_otras_mayusculas_se_sigue_rechazando(string comando)
    {
        // La regla previa de los comandos es más estricta que el índice y se conserva.
        var (repo, propia) = Preparar();
        repo.Agregar(new Empresa("IDENTIDAD RESERVADA"));
        var uow = new UnitOfWorkFalso();
        var resultado = await Ejecutar(comando, repo, propia, uow, "Identidad reservada");
        AfirmarRazonSocialDuplicada(resultado, Prefijo(comando));
        uow.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Razon_social_activa_duplicada_conserva_el_codigo_y_usa_el_texto_compartido_en_ca_ES(string comando)
    {
        var (repo, propia) = Preparar();
        repo.Agregar(new Empresa("Identidad reservada"));
        var uow = new UnitOfWorkFalso();
        var culturaAnterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ca-ES");
            var resultado = await Ejecutar(comando, repo, propia, uow, "IDENTIDAD RESERVADA");
            resultado.Error.Codigo.Should().Be(Prefijo(comando) + ".RazonSocialDuplicada");
            resultado.Error.Mensaje.Should().Be("Ja existeix una empresa amb aquesta raó social.");
            uow.VecesGuardado.Should().Be(0);
        }
        finally
        {
            CultureInfo.CurrentUICulture = culturaAnterior;
        }
    }

    private static string Prefijo(string comando) =>
        comando.Contains("Subcontrata", StringComparison.Ordinal) ? "Subcontrata"
        : comando.Contains("Cliente", StringComparison.Ordinal) ? "Cliente" : "Empresa";

    [Theory]
    [MemberData(nameof(Comandos))]
    public async Task Otro_Tenant_propietario_no_cuenta(string comando)
    {
        var (repo, propia) = Preparar();
        var baja = new Empresa("Identidad reservada");
        typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(baja, Guid.NewGuid());
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        var resultado = await Ejecutar(comando, repo, propia, new UnitOfWorkFalso(), "Identidad reservada");
        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData("EditarCliente")]
    [InlineData("EditarEmpresa")]
    [InlineData("EditarSubcontrata")]
    public async Task Su_propia_razon_social_no_es_duplicada(string comando)
    {
        var (repo, propia) = Preparar();
        (await Ejecutar(comando, repo, propia, new UnitOfWorkFalso(), " Identidad original ")).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData("EditarCliente", true)]
    [InlineData("EditarCliente", false)]
    [InlineData("EditarEmpresa", true)]
    [InlineData("EditarEmpresa", false)]
    [InlineData("EditarSubcontrata", true)]
    [InlineData("EditarSubcontrata", false)]
    public async Task Edicion_solo_detalla_la_baja_dentro_del_ambito_efectivo_antes_y_despues_de_una_carrera(
        string comando, bool esRazonSocial)
    {
        var repo = new EmpresaRepositorioFalso();
        var original = CrearEmpresa("Identidad original", "P1234567D");
        var duplicada = CrearEmpresa("Identidad reservada", "B12345674");
        repo.Agregar(original);
        repo.Agregar(duplicada);
        var uow = new UnitOfWorkFalso();
        var razonSocial = esRazonSocial ? duplicada.RazonSocial : original.RazonSocial;
        var cif = esRazonSocial ? original.Cif! : duplicada.Cif!;
        var choque = new DatoEmpresaDuplicadoException([esRazonSocial ? razonSocial : cif],
            esRazonSocial, new InvalidOperationException());
        var fuera = Ambito(visible: false);

        var activa = await Ejecutar(comando, repo, original, uow, razonSocial, fuera, cif);
        activa.EsFallido.Should().BeTrue();
        activa.Error.Codigo.Should().Be(Prefijo(comando) + (esRazonSocial ? ".RazonSocialDuplicada" : ".CifDuplicado"));
        duplicada.MarcarComoEliminado(Guid.NewGuid());
        var bajaFuera = await Ejecutar(comando, repo, original, uow, razonSocial, fuera, cif);
        var carreraFuera = await EjecutarCarreraDeEdicion(comando, repo, original, razonSocial, cif, fuera, choque);
        AfirmarMismoError(bajaFuera, activa);
        AfirmarMismoError(carreraFuera, activa);

        var dentro = Ambito(visible: true);
        var bajaDentro = await Ejecutar(comando, repo, original, uow, razonSocial, dentro, cif);
        var carreraDentro = await EjecutarCarreraDeEdicion(comando, repo, original, razonSocial, cif, dentro, choque);
        bajaDentro.Error.Codigo.Should().Be(esRazonSocial ? "Empresa.RazonSocialDeBaja" : "Empresa.CifDeBaja");
        bajaDentro.Error.Mensaje.Should().Contain("Restáurala");
        AfirmarMismoError(carreraDentro, bajaDentro);
        uow.VecesGuardado.Should().Be(0);

        Empresa CrearEmpresa(string nombre, string identificacionFiscal) => comando switch
        {
            "EditarCliente" => Empresa.CrearComoCliente(nombre, identificacionFiscal, false, null, null),
            "EditarSubcontrata" => Empresa.CrearComoSubcontrata(nombre, identificacionFiscal, "Gestionada"),
            _ => new Empresa(nombre, identificacionFiscal)
        };

        AlcanceDatosServiceFalso Ambito(bool visible)
        {
            Guid[] ids = visible ? [original.Id, duplicada.Id] : [original.Id];
            return new AlcanceDatosServiceFalso(tieneAccesoTotal: false,
                clienteIdsVisibles: comando == "EditarCliente" ? ids : [original.Id],
                empresaIdsParaGestion: comando == "EditarEmpresa" ? ids : [],
                subcontrataIdsParaGestion: comando == "EditarSubcontrata" ? [original.Id] : [],
                subcontrataIdsEliminadasParaGestion: comando == "EditarSubcontrata" && visible ? [duplicada.Id] : []);
        }
    }

    private static void AfirmarMismoError(Result resultado, Result esperado)
    {
        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(esperado.Error.Codigo);
        resultado.Error.Mensaje.Should().Be(esperado.Error.Mensaje);
    }

    private static async Task<Result> EjecutarCarreraDeEdicion(string comando, EmpresaRepositorioFalso repo, Empresa empresa,
        string razonSocial, string cif, IAlcanceDatosService alcance, DatoEmpresaDuplicadoException choque)
    {
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton(alcance).BuildServiceProvider();
        return comando switch
        {
            "EditarCliente" => await Traducir(new EditarClienteCommand(empresa.Id, razonSocial, cif, false, null)),
            "EditarEmpresa" => await Traducir(new EditarEmpresaCommand(empresa.Id, razonSocial, cif, [])),
            "EditarSubcontrata" => await Traducir(new EditarSubcontrataCommand(empresa.Id, razonSocial, cif, [], [])),
            _ => throw new ArgumentOutOfRangeException(nameof(comando))
        };

        Task<Result> Traducir<T>(T request) where T : ICommand =>
            new DuplicadosEmpresaBehavior<T, Result>(proveedor).Handle(request, _ => throw choque, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carrera_devuelve_el_mismo_error(bool baja)
    {
        var (repo, _) = Preparar();
        var existente = new Empresa("Ganadora");
        if (baja) existente.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(existente);
        var behavior = new DuplicadosEmpresaBehavior<CrearEmpresaCommand, Result<Guid>>(
            new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
                .AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso()).BuildServiceProvider());
        var resultado = await behavior.Handle(new CrearEmpresaCommand("Ganadora", null, []),
            _ => throw new DatoEmpresaDuplicadoException(["Ganadora"], true, new InvalidOperationException()), default);
        resultado.Error.Codigo.Should().Be(baja ? "Empresa.RazonSocialDeBaja" : "Empresa.RazonSocialDuplicada");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task Importacion_omite_la_fila_con_la_razon_social_de_una_baja_en_ambas_hojas(bool otroTenant, bool hojaEmpresas, bool reemplazar)
    {
        var repo = new EmpresaRepositorioFalso();
        var baja = new Empresa("Reservada");
        baja.MarcarComoEliminado(Guid.NewGuid());
        if (otroTenant)
            typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(baja, Guid.NewGuid());
        repo.Agregar(baja);
        var original = Empresa.CrearComoCliente("Original", "B12345674", false, null, null);
        if (reemplazar)
            repo.Agregar(original);
        var antes = repo.Empresas.Count;
        var uow = new UnitOfWorkFalso();
        var resultado = await Importar(repo, uow, hojaEmpresas, reemplazar, " Reservada ");

        // Éxito parcial (DCR-12 B): la fila se omite con su causa y el resto del archivo se guarda.
        resultado.EsExitoso.Should().BeTrue();
        uow.VecesGuardado.Should().Be(1);
        var omitidas = resultado.Valor.Omitidos.Where(o => o.Motivo.Contains("Restáurala", StringComparison.Ordinal));
        if (otroTenant)
        {
            omitidas.Should().BeEmpty();
        }
        else
        {
            omitidas.Should().ContainSingle().Which.Hoja.Should().Be(hojaEmpresas ? "Empresas" : "Clientes");
            repo.Empresas.Count.Should().Be(antes, "la fila omitida no da de alta ninguna Empresa");
            original.RazonSocial.Should().Be("Original", "un renombrado omitido no se aplica");
        }
        baja.EstaEliminado.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Importacion_respeta_mayusculas_del_indice(bool hojaEmpresas)
    {
        var repo = new EmpresaRepositorioFalso();
        var baja = new Empresa("RESERVADA");
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        (await Importar(repo, new UnitOfWorkFalso(), hojaEmpresas, false, "Reservada")).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Fusion_sin_reemplazo_no_comprueba_un_nombre_que_no_se_escribe()
    {
        var repo = new EmpresaRepositorioFalso();
        var baja = new Empresa("Reservada");
        baja.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(baja);
        var existente = Empresa.CrearComoCliente("Original", "B12345674", false, null, null);
        repo.Agregar(existente);
        (await Importar(repo, new UnitOfWorkFalso(), false, false, "Reservada")).EsExitoso.Should().BeTrue();
        existente.RazonSocial.Should().Be("Original");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Importacion_omite_la_segunda_fila_de_Clientes_que_escribe_la_misma_razon_social(bool reemplazar)
    {
        // La consulta solo ve la base: sin el registro en memoria, la segunda fila chocaría con el
        // índice en el SaveChangesAsync final y abortaría el archivo entero.
        var repo = new EmpresaRepositorioConsultaSoloLaBase();
        var original = Empresa.CrearComoCliente("Original", "P1234567D", false, null, null);
        if (reemplazar)
            repo.Agregar(original);
        repo.Guardar();
        var antes = repo.Empresas.Count;
        var uow = new UnitOfWorkFalso();
        var resultado = await Importar(repo, uow, new PlanImportacionCombinadaDto(Guid.NewGuid(),
            [
                new("Repetida", "B12345674", false, false, Cnae: "43.21", OrganizacionSpa: DatosAltaContraparte.SinSpa),
                new("Repetida", "P1234567D", false, YaExiste: reemplazar, Cnae: "43.21", OrganizacionSpa: DatosAltaContraparte.SinSpa)
            ], [], [], [], [], []), reemplazar);

        resultado.EsExitoso.Should().BeTrue();
        uow.VecesGuardado.Should().Be(1);
        repo.Empresas.Count(e => e.RazonSocial == "Repetida").Should().Be(1);
        repo.Empresas.Count.Should().Be(antes + 1);
        resultado.Valor.Omitidos.Should().ContainSingle(o => o.Hoja == "Clientes" && o.Descripcion == "Repetida");
        if (reemplazar)
            original.RazonSocial.Should().Be("Original", "el renombrado que repite una razón social de la hoja se omite");
    }

    private static Task<Result<ResultadoImportacionCombinadaDto>> Importar(EmpresaRepositorioFalso repo,
        UnitOfWorkFalso uow, bool hojaEmpresas, bool reemplazar, string razonSocial) =>
        Importar(repo, uow, new PlanImportacionCombinadaDto(Guid.NewGuid(),
            hojaEmpresas ? [] : [new(razonSocial, "B12345674", false, YaExiste: reemplazar, Cnae: "43.21", OrganizacionSpa: DatosAltaContraparte.SinSpa)],
            hojaEmpresas ? [new(razonSocial, [], false)] : [], [], [], [], []), reemplazar);

    private static Task<Result<ResultadoImportacionCombinadaDto>> Importar(EmpresaRepositorioFalso repo,
        UnitOfWorkFalso uow, PlanImportacionCombinadaDto plan, bool reemplazar)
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
        plan = plan with
        {
            ClientesAlAnalizar = plan.Clientes.Where(c => c.YaExiste)
                .ToDictionary(c => c.Fila, c => contexto.ListaEmpresas.Single(e => e.Cif == c.Cif).Id),
        };
        return handler.Handle(new EjecutarImportacionCombinadaCommand(plan, reemplazar), default);
    }

    /// <summary>Como el repositorio real: la consulta de duplicados no ve las altas pendientes de guardar.</summary>
    private sealed class EmpresaRepositorioConsultaSoloLaBase : EmpresaRepositorioFalso, IEmpresaRepository
    {
        private HashSet<Guid> _guardadas = [];

        /// <summary>Lo agregado hasta aquí cuenta como ya guardado en la base.</summary>
        public void Guardar() => _guardadas = Empresas.Select(e => e.Id).ToHashSet();

        Task<Empresa?> IEmpresaRepository.ObtenerDuplicadaPorRazonSocialAsync(string razonSocial, Guid? excluirId, CancellationToken cancellationToken) =>
            Task.FromResult(Empresas.FirstOrDefault(e => _guardadas.Contains(e.Id) && e.TenantId == TenantPropietarioId
                && e.RazonSocial == razonSocial.Trim() && e.Id != excluirId));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Carrera_de_razon_social_acota_las_altas(bool baja, bool visible)
    {
        var (repo, _) = Preparar();
        var existente = Empresa.CrearComoCliente("Ganadora", "X1234567L", false, null, null);
        if (baja) existente.MarcarComoEliminado(Guid.NewGuid());
        repo.Agregar(existente);
        using var proveedor = new ServiceCollection().AddSingleton<IEmpresaRepository>(repo)
            .AddSingleton<IAlcanceDatosService>(
                new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: visible ? [existente.Id] : [])).BuildServiceProvider();
        var carrera = new DatoEmpresaDuplicadoException(["Ganadora"], true, new InvalidOperationException());

        var cliente = await new DuplicadosEmpresaBehavior<CrearClienteCommand, Result<Guid>>(proveedor).Handle(
            new CrearClienteCommand("Ganadora", "B12345674", false, null, "43.21", "No tiene SPA"), _ => throw carrera, default);
        var subcontrata = await new DuplicadosEmpresaBehavior<CrearSubcontrataCommand, Result<Guid>>(proveedor).Handle(
            new CrearSubcontrataCommand("Ganadora", "B12345674", [], []), _ => throw carrera, default);
        if (baja && visible)
        {
            cliente.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
            subcontrata.Error.Codigo.Should().Be("Empresa.RazonSocialDeBaja");
        }
        else
        {
            AfirmarRazonSocialDuplicada(cliente, "Cliente");
            AfirmarRazonSocialDuplicada(subcontrata, "Subcontrata");
        }
    }

    [Theory]
    [InlineData(" Reservada ", false, false)]
    [InlineData("Reservada", true, true)]
    [InlineData("RESERVADA", false, true)]
    public async Task Importacion_simple_comprueba_bajas_normalizacion_y_Tenant_propietario(
        string razonSocial, bool otroTenant, bool exito)
    {
        var escenario = new CaeManager.Application.Tests.Importacion.EscenarioImportacion();
        var baja = new Empresa("Reservada");
        baja.MarcarComoEliminado(Guid.NewGuid());
        if (otroTenant)
            typeof(EntidadConTenant).GetProperty(nameof(Empresa.TenantId))!.SetValue(baja, Guid.NewGuid());
        escenario.EmpresaRepositorio.Agregar(baja);
        var plan = CaeManager.Application.Tests.Importacion.EscenarioImportacion.Plan(
            empresas: [new(razonSocial, false)]);
        var resultado = await escenario.Handler().Handle(
            new CaeManager.Application.Importacion.Commands.EjecutarImportacion.EjecutarImportacionCommand(plan), default);
        // Éxito parcial (DCR-12 B): la fila se omite con su causa, no se aborta el archivo.
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.EmpresasCreadas.Should().Be(exito ? 1 : 0);
        var omitidas = resultado.Valor.Omitidos.Where(o => o.Motivo.Contains("Restáurala", StringComparison.Ordinal));
        if (exito)
            omitidas.Should().BeEmpty();
        else
            omitidas.Should().ContainSingle().Which.Descripcion.Should().Be(razonSocial);
        baja.EstaEliminado.Should().BeTrue();
    }
    private static (EmpresaRepositorioFalso, Empresa) Preparar()
    {
        var repo = new EmpresaRepositorioFalso();
        var propia = Empresa.CrearComoCliente("Identidad original", "P1234567D", false, null, null);
        repo.Agregar(propia);
        return (repo, propia);
    }

    private static async Task<Result> Ejecutar(string comando, EmpresaRepositorioFalso repo, Empresa empresa,
        UnitOfWorkFalso uow, string razonSocial, IAlcanceDatosService? ambito = null, string cif = "B12345674")
    {
        var contexto = new CaeManager.Application.Tests.Documentos.EmpresasQueryContextFalso();
        var alcance = ambito ?? new AlcanceDatosServiceFalso();
        var relaciones = new RelacionesVacias();
        return comando switch
        {
            "CrearCliente" => await DuplicadosCifEmpresaTests.TraducirAltaAsync(new CrearClienteCommandHandler(repo, uow, new CurrentUserServiceFalso(),
                new TransaccionDeComandoFalsa(), new BloqueoCarteraUsuarioFalso(),
                new DirectorioDestinosCarteraFalso(new DestinoCartera(true, "GestorCae", null, false))),
                new CrearClienteCommand(razonSocial, "B12345674", false, null, "43.21", "No tiene SPA"), alcance),
            "EditarCliente" => await new EditarClienteCommandHandler(repo, alcance, uow, new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarClienteCommand(empresa.Id, razonSocial, cif, false, null, empresa.Version), default),
            "CrearEmpresa" => await DuplicadosCifEmpresaTests.TraducirAltaAsync(
                new CrearEmpresaCommandHandler(repo, relaciones, contexto, alcance, uow, LimitesDePrueba.SinEmpresaPropia()),
                new CrearEmpresaCommand(razonSocial, "B12345674", []), alcance),
            "EditarEmpresa" => await new EditarEmpresaCommandHandler(repo, relaciones, contexto, null!, alcance, uow,
                    new Configuracion.TenantActualFijo(Guid.NewGuid()), Comercial.OutboundCerradoTenantTecFijo.Abierto(),
                    new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarEmpresaCommand(empresa.Id, razonSocial, cif, [], Version: empresa.Version), default),
            "CrearSubcontrata" => await DuplicadosCifEmpresaTests.TraducirAltaAsync(
                new CrearSubcontrataCommandHandler(repo, relaciones, contexto, alcance, uow),
                new CrearSubcontrataCommand(razonSocial, "B12345674", [], []), alcance),
            "EditarSubcontrata" => await new EditarSubcontrataCommandHandler(repo, relaciones, contexto, null!, alcance, uow,
                    new Configuracion.TenantActualFijo(Guid.NewGuid()), Comercial.OutboundCerradoTenantTecFijo.Abierto(), new UsoCifEmpresaContratistaEnMemoria())
                .Handle(new EditarSubcontrataCommand(empresa.Id, razonSocial, cif, [], [], empresa.Version), default),
            _ => throw new ArgumentOutOfRangeException(nameof(comando))
        };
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
