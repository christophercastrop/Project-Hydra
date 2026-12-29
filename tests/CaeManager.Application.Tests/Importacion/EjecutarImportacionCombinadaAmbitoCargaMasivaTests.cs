using CaeManager.Application.Common;
using CaeManager.Application.Importacion;
using CaeManager.Application.Importacion.Commands.EjecutarImportacionCombinada;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;
using ClientesFalsos = CaeManager.Application.Tests.Clientes;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Ámbito efectivo del Coordinador CAE en la carga combinada, que además de crear MODIFICA entidades existentes
/// (Clientes empresariales, Empresas con sus Relaciones Empresariales, Centros, Trabajadores). Cada rama de escritura
/// se prueba con una cartera que deja fuera la entidad: la fila se omite y se cuenta, y no se escribe nada.
/// </summary>
public class EjecutarImportacionCombinadaAmbitoCargaMasivaTests
{
    private const string Proveedora = "Instalaciones Únicas S.L.";
    private const string ClienteDentro = "Cliente Dentro S.A.";
    private const string ClienteFuera = "Cliente Fuera S.A.";

    private static Empresa Cliente(string razonSocial, string cif) =>
        Empresa.CrearComoCliente(razonSocial, cif, false, notas: null, ejecutivoUsuarioId: null);

    private static ClientesFalsos.AlcanceDatosServiceFalso Cartera(
        IReadOnlyList<Guid>? clientes = null, IReadOnlyList<Guid>? empresas = null,
        IReadOnlyList<Guid>? centros = null, IReadOnlyList<Guid>? trabajadores = null) =>
        new(tieneAccesoTotal: false, clienteIdsVisibles: clientes ?? [], empresaIdsParaGestion: empresas ?? [],
            centroIdsParaGestion: centros ?? [], trabajadorIdsVisibles: trabajadores ?? []);

    private static (EscenarioImportacionCombinada Escenario, Empresa Dentro, Empresa Fuera, Empresa Proveedora) Escenario()
    {
        var escenario = new EscenarioImportacionCombinada();
        var dentro = Cliente(ClienteDentro, "B12345674");
        var fuera = Cliente(ClienteFuera, "A58818501");
        var proveedora = new Empresa(Proveedora);
        escenario.EmpresaRepositorio.Empresas.AddRange([dentro, fuera, proveedora]);
        return (escenario, dentro, fuera, proveedora);
    }

    private static TrabajadorImportadoDto Trabajador() =>
        new(Proveedora, "Lucía", "Fernández", "99999999R", null, null, YaExiste: false, Fila: 2);

    /// <summary>
    /// La Empresa propia no está en la lista de Clientes de una autoridad acotada. Aun así, la razón social que declara la fila
    /// con su CIF no lleva al Cliente empresarial visible que ya la usa, y el motivo no distingue la causa si la cartera recorta.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_fila_con_el_CIF_de_la_Empresa_propia_no_escribe_en_otro_Cliente_con_la_cartera_acotada(bool carteraUniversal)
    {
        var escenario = new EscenarioImportacionCombinada();
        var propia = new Empresa(Proveedora, "B10380202");
        var visible = Cliente(ClienteDentro, "B12345674");
        var planta = new Centro(visible.Id, propia.Id, "Planta Norte");
        escenario.EmpresaRepositorio.Empresas.AddRange([propia, visible]);
        escenario.CentrosContexto.ListaCentros.Add(planta);
        IAlcanceDatosService alcance = carteraUniversal
            ? new CarteraUniversalConListaExplicita([visible.Id], [propia.Id], [planta.Id])
            : Cartera(clientes: [visible.Id], empresas: [propia.Id], centros: [planta.Id]);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(ClienteDentro, "B10380202", false, YaExiste: true, Fila: 2)],
            // Si se resolviera, se crearía una Relación Empresarial: el doble de este escenario lanza.
            empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [ClienteDentro], YaExiste: true, Fila: 3)],
            centros: [new CentroImportadoDto("Planta Norte", ClienteDentro, Proveedora, "C-9", "Calle Nueva, 1", null, null, YaExiste: true, Fila: 4)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true, alcance: alcance, autoridad: AutoridadCargaMasiva.Acotada);

        (planta.CodigoCentro, planta.Direccion, propia.EsCritico).Should().Be((null, null, (bool?)null));
        resultado.Omitidos.Select(o => o.Fila).Should().Equal(2, 3, 4);
        resultado.Omitidos.Should().OnlyContain(o => o.Motivo.Contains(carteraUniversal ? "la empresa de tu organización" : "fuera de tu ámbito"));
    }

    /// <summary>Con una razón social que nadie más usa, la Empresa propia no queda como Cliente: un Centro propio no se modifica.</summary>
    [Fact]
    public async Task La_fila_con_el_CIF_de_la_Empresa_propia_no_abre_sus_Centros_propios_a_la_cartera_universal()
    {
        var escenario = new EscenarioImportacionCombinada();
        var propia = new Empresa(Proveedora, "B10380202");
        var centroPropio = new Centro(propia.Id, propia.Id, "Nave norte");
        escenario.EmpresaRepositorio.Empresas.Add(propia);
        escenario.CentrosContexto.ListaCentros.Add(centroPropio);
        var alcance = new CarteraUniversalConListaExplicita([], [propia.Id], [centroPropio.Id]);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Nombre Nuevo S.L.", "B10380202", false, YaExiste: true, Fila: 2)],
            centros: [new CentroImportadoDto("Nave norte", "Nombre Nuevo S.L.", Proveedora, "C-9", "Calle Nueva, 1", null, null, YaExiste: true, Fila: 3)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true, alcance: alcance, autoridad: AutoridadCargaMasiva.Acotada);

        (centroPropio.CodigoCentro, centroPropio.Direccion, resultado.CentrosActualizados).Should().Be((null, null, 0));
        resultado.Omitidos.Select(o => o.Fila).Should().Equal(2, 3);
    }

    /// <summary>
    /// Que el CIF declarado sea de un Cliente fuera de la cartera o de nadie no cambia lo que se dice de las filas que citan el
    /// nombre, tampoco si solo cambian las mayúsculas y la fila de Clientes sí se escribe.
    /// </summary>
    [Theory]
    [InlineData("A58818501", false, false)]
    [InlineData("P1234567D", false, false)]
    [InlineData("A58818501", true, false)]
    [InlineData("P1234567D", true, false)]
    [InlineData("P1234567D", true, true)]
    [InlineData("P1234567D", true, false, true)]
    public async Task Un_nombre_de_la_cartera_con_otro_CIF_omite_las_filas_que_lo_citan_con_el_mismo_motivo(
        string cif, bool enMayusculas, bool carteraUniversal, bool sinCifEnElSistema = false)
    {
        var (escenario, dentro, _, proveedora) = Escenario();
        if (sinCifEnElSistema) dentro.Actualizar(dentro.RazonSocial, null);
        var nombre = enMayusculas ? dentro.RazonSocial.ToUpperInvariant() : dentro.RazonSocial;
        IAlcanceDatosService alcance = carteraUniversal
            ? new CarteraUniversalConListaExplicita([dentro.Id], [proveedora.Id], [])
            : Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]);
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto(nombre, cif, false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto(proveedora.RazonSocial, [nombre], YaExiste: true, Fila: 3)],
            centros: [new CentroImportadoDto("Planta Norte", nombre, proveedora.RazonSocial, null, null, null, null, YaExiste: false, Fila: 4)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true, alcance: alcance, autoridad: AutoridadCargaMasiva.Acotada);

        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        var queCitan = resultado.Omitidos.Where(o => o.Hoja != "Clientes").ToList();
        queCitan.Select(o => o.Fila).Should().Equal(3, 4);
        queCitan.Should().OnlyContain(o => o.Motivo == MotivosDeOmision.ClienteConOtroCif(nombre));
    }

    [Fact]
    public async Task Coordinador_no_actualiza_un_Cliente_empresarial_existente_fuera_de_su_ambito()
    {
        var (escenario, dentro, fuera, _) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Cliente Fuera Renombrado S.A.", "A58818501", EsCritico: false, YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(clientes: [dentro.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        fuera.RazonSocial.Should().Be(ClienteFuera, "la fila fuera de ámbito no se escribe");
        resultado.ClientesActualizados.Should().Be(0);
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Fact]
    public async Task Coordinador_con_Reemplazar_deja_intacta_una_Relacion_Empresarial_con_un_Cliente_fuera_de_su_ambito_sin_omitir_la_fila()
    {
        var (escenario, dentro, fuera, proveedora) = Escenario();
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, fuera.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [ClienteDentro], YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        escenario.Relaciones.Cerradas.Should().BeEmpty("cerrar la Relación con un Cliente ajeno es una escritura fuera de ámbito");
        resultado.Omitidos.Should().BeEmpty("una Relación vigente con un Cliente de fuera no se toca ni omite la fila: omitirla delataría esa Relación");
        resultado.EmpresasActualizadas.Should().Be(1);
    }

    /// <summary>
    /// Con cartera acotada, el aviso de la Relación que se queda solo nombra Clientes del ámbito y no nombra el Centro que la sostiene,
    /// que puede no verse; la Relación con un Cliente de fuera ni se cierra ni se menciona.
    /// </summary>
    [Fact]
    public async Task El_aviso_de_una_Relacion_con_operacion_viva_no_nombra_nada_fuera_del_ambito()
    {
        var (escenario, dentro, fuera, proveedora) = Escenario();
        foreach (var cliente in new[] { dentro, fuera })
        {
            escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, cliente.Id, DateTime.UtcNow));
            escenario.CentrosContexto.ListaCentros.Add(new Centro(cliente.Id, proveedora.Id, "Planta Reservada", null, null, null, null));
        }

        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, ClientesConRelacion: [dentro.Id])]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        escenario.Relaciones.Cerradas.Should().BeEmpty();
        resultado.EmpresasActualizadas.Should().Be(0);
        resultado.Advertencias.Should().Equal(
            new ItemImportacionDto("Empresas", 2, Proveedora, MotivosDeOmision.RelacionConOperacionViva([dentro.RazonSocial])));
        resultado.Advertencias[0].Motivo.Should().Contain(ClienteDentro).And.NotContain("Planta Reservada").And.NotContain(ClienteFuera);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_contador_de_Empresas_actualizadas_no_delata_una_Relacion_Empresarial_con_un_Cliente_fuera_de_ambito(bool conRelacionOculta)
    {
        var (escenario, dentro, fuera, proveedora) = Escenario();
        if (conRelacionOculta)
            escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, fuera.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.EmpresasActualizadas.Should().Be(0, "con o sin Relación oculta el resultado visible es el mismo");
        escenario.Relaciones.Cerradas.Should().BeEmpty();
    }

    [Fact]
    public async Task Coordinador_no_toca_una_Empresa_existente_fuera_de_su_ambito()
    {
        var (escenario, dentro, _, _) = Escenario();
        var homonimoVisible = Cliente(ClienteDentro.ToUpperInvariant(), "P1234567D");
        escenario.EmpresaRepositorio.Empresas.Add(homonimoVisible);
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [ClienteDentro], YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(clientes: [dentro.Id, homonimoVisible.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        escenario.Relaciones.Agregadas.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito",
            "la Empresa se autoriza antes de evaluar los Clientes empresariales que cita la fila");
    }

    [Fact]
    public async Task Coordinador_no_crea_una_Empresa_asociada_a_un_Cliente_fuera_de_su_ambito()
    {
        var (escenario, dentro, _, _) = Escenario();
        escenario.Relaciones.Permitir = true;
        var antes = escenario.EmpresaRepositorio.Empresas.Count;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto("Empresa Nueva S.L.", [ClienteFuera], YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(clientes: [dentro.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        escenario.EmpresaRepositorio.Empresas.Should().HaveCount(antes);
        resultado.EmpresasCreadas.Should().Be(0);
        escenario.Relaciones.Agregadas.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reemplazar_exige_que_el_Cliente_empresarial_citado_este_en_cartera(bool clienteExiste, bool clienteEnCartera)
    {
        var (escenario, dentro, fuera, proveedora) = Escenario();
        if (!clienteExiste)
            escenario.EmpresaRepositorio.Empresas.Remove(fuera);
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, dentro.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(empresas:
            [new EmpresaCombinadaImportadaDto(Proveedora, [ClienteFuera], YaExiste: true, Fila: 2, ClientesConRelacion: [dentro.Id])]);
        var cartera = Cartera(clientes: clienteEnCartera ? [dentro.Id, fuera.Id] : [dentro.Id], empresas: [proveedora.Id]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: cartera, autoridad: AutoridadCargaMasiva.Acotada);

        if (clienteEnCartera)
        {
            resultado.Omitidos.Should().BeEmpty();
            resultado.EmpresasActualizadas.Should().Be(1);
            escenario.Relaciones.Cerradas.Should().ContainSingle().Which.Should().Be((proveedora.Id, dentro.Id));
            escenario.Relaciones.Agregadas.Should().ContainSingle().Which.Should().Be((proveedora.Id, fuera.Id));
            return;
        }

        resultado.Omitidos.Should().ContainSingle().Which.Should().Be(new ItemImportacionDto(
            "Empresas", 2, Proveedora, AmbitoCargaMasiva.Motivo("Esta empresa o alguno de sus Clientes empresariales asociados")));
        resultado.EmpresasActualizadas.Should().Be(0);
        escenario.Relaciones.Cerradas.Should().BeEmpty();
        escenario.Relaciones.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task D7_un_Cliente_creado_por_el_fichero_no_amplia_el_ambito_y_su_Centro_se_omite()
    {
        var (escenario, _, _, proveedora) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Cliente Nuevo S.A.", "P1234567D", EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            centros: [new CentroImportadoDto("Planta Nueva", "Cliente Nuevo S.A.", Proveedora, null, null, null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.ClientesCreados.Should().Be(1, "crear un Cliente empresarial es una alta permitida (D-7: no concede cartera)");
        resultado.CentrosCreados.Should().Be(0);
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    /// <summary>
    /// Decisión de Chris, 2026-11-03: la Empresa que crea la propia carga no entra en el ámbito de quien carga, y el resultado
    /// lo dice en su fila y en las que la citan en vez del motivo uniforme (que aquí no oculta nada).
    /// </summary>
    [Fact]
    public async Task Una_Empresa_creada_por_el_fichero_no_amplia_el_ambito_y_el_resultado_dice_que_pedir()
    {
        const string nueva = "Empresa Nueva S.L.";
        var (escenario, dentro, _, proveedora) = Escenario();
        var alcance = Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]);
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(nueva, [], YaExiste: false, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Nueva", ClienteDentro, nueva, null, null, null, null, YaExiste: false, Fila: 2)],
            trabajadores: [new TrabajadorImportadoDto(nueva, "Lucía", "Fernández", "99999999R", null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: alcance, autoridad: AutoridadCargaMasiva.Acotada);

        resultado.EmpresasCreadas.Should().Be(1);
        resultado.CentrosCreados.Should().Be(0);
        resultado.TrabajadoresCreados.Should().Be(0);
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        escenario.TrabajadorRepositorio.Trabajadores.Should().BeEmpty();

        resultado.Advertencias.Should().ContainSingle().Which.Motivo.Should().Be(
            $"Empresa «{nueva}» creada, pero no queda en tu ámbito durante esta carga: no se da de alta nada que dependa de ella en este archivo. Si al volver a cargar esas filas sigue fuera de tu ámbito, pide a la Dirección CAE que amplíe las empresas que tienes asignadas para verla.");
        resultado.Omitidos.Should().HaveCount(2).And.OnlyContain(o => o.Motivo ==
            $"La empresa «{nueva}» se ha creado con esta importación, pero no queda en tu ámbito durante la misma carga: la fila no se ha escrito. Vuelve a cargar esta fila; si sigue fuera de tu ámbito, pide a la Dirección CAE que amplíe las empresas que tienes asignadas para verla.");
    }

    [Fact]
    public async Task Una_segunda_fila_de_la_Empresa_creada_no_distingue_un_Cliente_empresarial_inexistente_de_uno_fuera_de_ambito()
    {
        // Codex sobre dff89fbe3: un plan presentado directamente al handler puede repetir la Empresa.
        const string nueva = "Empresa Nueva S.L.";
        async Task<string> MotivoDeLaSegundaFila(string clienteCitado)
        {
            var (escenario, dentro, _, proveedora) = Escenario();
            var plan = EscenarioImportacionCombinada.Plan(empresas:
            [
                new EmpresaCombinadaImportadaDto(nueva, [], YaExiste: false, Fila: 2),
                new EmpresaCombinadaImportadaDto(nueva, [clienteCitado], YaExiste: false, Fila: 3),
            ]);
            var resultado = await escenario.EjecutarAsync(plan,
                alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);
            return resultado.Omitidos.Should().ContainSingle().Which.Motivo;
        }

        (await MotivoDeLaSegundaFila("Cliente Inexistente S.A.")).Should().Be(await MotivoDeLaSegundaFila(ClienteFuera));
    }

    [Fact]
    public async Task Administrador_que_crea_una_Empresa_no_recibe_aviso_de_ambito()
    {
        const string nueva = "Empresa Nueva S.L.";
        var (escenario, _, _, _) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(nueva, [], YaExiste: false, Fila: 2)],
            trabajadores: [new TrabajadorImportadoDto(nueva, "Lucía", "Fernández", "99999999R", null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(empresas: []), autoridad: AutoridadCargaMasiva.Total);

        resultado.TrabajadoresCreados.Should().Be(1);
        resultado.Advertencias.Should().BeEmpty("la autoridad Total no recorta, así que la Empresa creada queda dentro");
        resultado.Omitidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_Centro_de_una_Empresa_creada_por_el_fichero_y_un_Cliente_fuera_de_ambito_conserva_el_motivo_uniforme()
    {
        const string nueva = "Empresa Nueva S.L.";
        var (escenario, _, _, proveedora) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(nueva, [], YaExiste: false, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Nueva", ClienteFuera, nueva, null, null, null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(clientes: [], empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Be(
            AmbitoCargaMasiva.Motivo("El Cliente empresarial o la empresa de este centro"),
            "el Cliente empresarial existente fuera del ámbito no se nombra aunque la Empresa la haya creado el fichero");
    }

    [Fact]
    public async Task Coordinador_no_crea_un_Centro_cuya_Empresa_esta_fuera_de_su_ambito()
    {
        var (escenario, dentro, _, _) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(centros:
            [new CentroImportadoDto("Planta Nueva", ClienteDentro, Proveedora, null, null, null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(clientes: [dentro.Id], empresas: []), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.CentrosCreados.Should().Be(0);
        escenario.CentroRepositorio.Centros.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Centro_con_referencias_ausentes_o_fuera_de_cartera_se_omite_con_el_mismo_motivo(bool existenReferencias)
    {
        var (escenario, dentro, fuera, proveedora) = Escenario();
        var empresaVisible = new Empresa("Empresa Homónima S.L.");
        var homonimaVisible = new Empresa("EMPRESA HOMÓNIMA S.L.");
        escenario.EmpresaRepositorio.Empresas.AddRange([empresaVisible, homonimaVisible]);
        if (!existenReferencias)
        {
            escenario.EmpresaRepositorio.Empresas.Remove(fuera);
            escenario.EmpresaRepositorio.Empresas.Remove(proveedora);
        }

        var centro = new Centro(dentro.Id, empresaVisible.Id, "Planta Vieja", codigoCentro: "OLD");
        escenario.CentrosContexto.ListaCentros.Add(centro);
        var plan = EscenarioImportacionCombinada.Plan(centros:
        [
            new CentroImportadoDto("Planta Nueva", ClienteFuera, empresaVisible.RazonSocial, null, null, null, null, YaExiste: false, Fila: 2),
            new CentroImportadoDto(centro.Nombre, ClienteDentro, Proveedora, "NUEVO", null, null, null, YaExiste: true, Fila: 3),
        ]);
        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true, autoridad: AutoridadCargaMasiva.Acotada,
            alcance: Cartera(clientes: [dentro.Id], empresas: [empresaVisible.Id, homonimaVisible.Id], centros: [centro.Id]));

        var motivo = AmbitoCargaMasiva.Motivo("El Cliente empresarial o la empresa de este centro");
        resultado.Omitidos.Should().Equal(
            new ItemImportacionDto("Centros", 2, "Planta Nueva", motivo),
            new ItemImportacionDto("Centros", 3, centro.Nombre, motivo));
        resultado.CentrosCreados.Should().Be(0);
        resultado.CentrosActualizados.Should().Be(0);
        centro.CodigoCentro.Should().Be("OLD");
    }

    [Fact]
    public async Task Coordinador_no_da_de_alta_un_Trabajador_de_una_Empresa_fuera_de_su_ambito()
    {
        var (escenario, _, _, _) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(trabajadores: [Trabajador()]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: Cartera(), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.TrabajadoresCreados.Should().Be(0);
        escenario.TrabajadorRepositorio.Trabajadores.Should().BeEmpty();
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Fact]
    public async Task Coordinador_con_la_Empresa_dentro_de_su_ambito_si_da_de_alta_al_Trabajador()
    {
        var (escenario, _, _, proveedora) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(trabajadores: [Trabajador()]);

        var resultado = await escenario.EjecutarAsync(plan,
            alcance: Cartera(empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.TrabajadoresCreados.Should().Be(1);
        resultado.Omitidos.Should().BeEmpty();
    }

    [Fact]
    public async Task Administrador_no_se_recorta_en_la_carga_combinada()
    {
        var (escenario, _, _, _) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(trabajadores: [Trabajador()]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: Cartera(), autoridad: AutoridadCargaMasiva.Total);

        resultado.TrabajadoresCreados.Should().Be(1);
    }

    [Fact]
    public async Task Coordinador_no_actualiza_un_Centro_existente_fuera_de_su_ambito()
    {
        var (escenario, dentro, _, proveedora) = Escenario();
        var centro = new Centro(dentro.Id, proveedora.Id, "Planta Vieja", codigoCentro: "OLD");
        escenario.CentrosContexto.ListaCentros.Add(centro);
        var plan = EscenarioImportacionCombinada.Plan(centros:
            [new CentroImportadoDto("Planta Vieja", ClienteDentro, Proveedora, "NUEVO", null, null, null, YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id], centros: []), autoridad: AutoridadCargaMasiva.Acotada);

        centro.CodigoCentro.Should().Be("OLD", "el Centro existente fuera de ámbito no se escribe");
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Fact]
    public async Task Coordinador_no_actualiza_un_Trabajador_existente_fuera_de_su_ambito()
    {
        var (escenario, _, _, proveedora) = Escenario();
        var existente = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(proveedora.Id, "Lucía", "Fernández", "99999999R", email: "viejo@x.es");
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(existente);
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto(Proveedora, "Lucía", "Fernández", "99999999R", null, "nuevo@x.es", YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: Cartera(empresas: [proveedora.Id], trabajadores: []), autoridad: AutoridadCargaMasiva.Acotada);

        existente.Email.Should().Be("viejo@x.es");
        resultado.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
    }

    [Fact]
    public async Task Un_DNI_en_la_Papelera_se_omite_con_el_motivo_de_fuera_de_ambito_para_el_Coordinador_y_con_Papelera_para_el_Administrador()
    {
        var (escenario, _, _, proveedora) = Escenario();
        escenario.TrabajadorRepositorio.DnisEnPapelera.Add("99999999R");
        var plan = EscenarioImportacionCombinada.Plan(trabajadores: [Trabajador()]);

        var coordinador = await escenario.EjecutarAsync(plan,
            alcance: Cartera(empresas: [proveedora.Id]), autoridad: AutoridadCargaMasiva.Acotada);
        var (escenarioAdmin, _, _, _) = Escenario();
        escenarioAdmin.TrabajadorRepositorio.DnisEnPapelera.Add("99999999R");
        var administrador = await escenarioAdmin.EjecutarAsync(plan, alcance: Cartera(), autoridad: AutoridadCargaMasiva.Total);

        var motivoCoordinador = coordinador.Omitidos.Should().ContainSingle().Subject.Motivo;
        motivoCoordinador.Should().Contain("fuera de tu ámbito").And.NotContain("Papelera",
            "«restáuralo» le diría a un Coordinador CAE que ese DNI existe en el Tenant aunque no sea de su cartera");
        administrador.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("Papelera");
    }

    private const string CifDeBaja = "B76543214";

    private static (EscenarioImportacionCombinada Escenario, Empresa Dentro, Empresa DadaDeBaja) EscenarioConBaja()
    {
        var (escenario, dentro, _, _) = Escenario();
        var baja = Cliente("Cliente Dado De Baja S.A.", CifDeBaja);
        baja.MarcarComoEliminado(Guid.NewGuid());
        escenario.EmpresaRepositorio.Empresas.Add(baja);
        return (escenario, dentro, baja);
    }

    [Theory]
    [InlineData("B76543214")]
    [InlineData("  b76543214 ")]
    public async Task Coordinador_con_el_CIF_de_una_Empresa_dada_de_baja_omite_la_fila_sin_abortar_ni_crear_nada(string cif)
    {
        var (escenario, dentro, _) = EscenarioConBaja();
        var antes = escenario.EmpresaRepositorio.Empresas.Count;
        var plan = EscenarioImportacionCombinada.Plan(clientes:
        [
            new ClienteImportadoDto("Nombre Nuevo S.A.", cif, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"),
            new ClienteImportadoDto("Otro Nombre S.A.", cif, EsCritico: false, YaExiste: false, Fila: 3, Cnae: "43.21", OrganizacionSpa: "No tiene SPA"),
        ]);

        var resultado = await escenario.Handler(Cartera(clientes: [dentro.Id]), AutoridadCargaMasiva.Acotada)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeTrue("el error propio de baja delataría que existe esa Empresa dada de baja");
        resultado.Valor.ClientesCreados.Should().Be(0);
        escenario.EmpresaRepositorio.Empresas.Should().HaveCount(antes, "la fila omitida no escribe nada");
        resultado.Valor.Omitidos.Should().HaveCount(2).And.OnlyContain(o => o.Motivo.Contains("fuera de tu ámbito"));
    }

    [Fact]
    public async Task Las_filas_que_citan_el_Cliente_omitido_por_baja_se_tratan_como_las_de_un_Cliente_fuera_de_ambito()
    {
        var (escenario, dentro, _) = EscenarioConBaja();
        var plan = EscenarioImportacionCombinada.Plan(
            clientes: [new ClienteImportadoDto("Cliente Dado De Baja S.A.", CifDeBaja, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")],
            empresas: [new EmpresaCombinadaImportadaDto("Proveedora Nueva S.L.", ["Cliente Dado De Baja S.A."], YaExiste: false, Fila: 2)],
            centros: [new CentroImportadoDto("Planta Nueva", "Cliente Dado De Baja S.A.", Proveedora, null, null, null, null, YaExiste: false, Fila: 2)]);

        var resultado = await escenario.Handler(Cartera(clientes: [dentro.Id], empresas: [escenario.EmpresaRepositorio.Empresas.First(e => e.RazonSocial == Proveedora).Id]), AutoridadCargaMasiva.Acotada)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.EmpresasCreadas.Should().Be(0, "la Empresa que cita ese Cliente se omite entera, sin crearla a medias");
        resultado.Valor.CentrosCreados.Should().Be(0);
        resultado.Valor.Omitidos.Should().HaveCount(3).And.OnlyContain(o => o.Motivo.Contains("fuera de tu ámbito"));
    }

    [Fact]
    public async Task Con_todos_los_Clientes_visibles_el_CIF_de_una_baja_conserva_el_error_accionable()
    {
        var (escenario, _, _) = EscenarioConBaja();
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Nombre Nuevo S.A.", CifDeBaja, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);

        var resultado = await escenario.Handler(new ClientesFalsos.AlcanceDatosServiceFalso(tieneAccesoTotal: true), AutoridadCargaMasiva.Acotada)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
    }

    /// <summary>
    /// Asignación de Cartera universal expresada como lista explícita: la lista trae los Clientes empresariales vivos (el
    /// filtro global deja fuera la baja), pero el acto alcanza el Tenant entero (#2117).
    /// </summary>
    private sealed class CarteraUniversalConListaExplicita(
        IReadOnlyList<Guid> clientes, IReadOnlyList<Guid>? empresas = null, IReadOnlyList<Guid>? centros = null)
        : ClientesFalsos.AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: clientes, empresaIdsParaGestion: empresas ?? [],
            centroIdsParaGestion: centros ?? [], trabajadorIdsVisibles: []), IAlcanceDatosService
    {
        public Task<bool> AlcanzaElTenantEnteroAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task Con_cartera_universal_en_lista_explicita_el_CIF_de_una_baja_conserva_el_error_accionable()
    {
        var (escenario, dentro, _) = EscenarioConBaja();
        var antes = escenario.EmpresaRepositorio.Empresas.Count;
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Nombre Nuevo S.A.", CifDeBaja, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);

        var resultado = await escenario.Handler(new CarteraUniversalConListaExplicita([dentro.Id]), AutoridadCargaMasiva.Acotada)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeFalse("con el Tenant entero alcanzado no hay nada fuera del ámbito que ocultar");
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
        escenario.EmpresaRepositorio.Empresas.Should().HaveCount(antes, "el error aborta el archivo sin escribir nada");
    }

    [Fact]
    public async Task Con_la_baja_en_la_lista_explicita_de_quien_carga_se_conserva_el_error_accionable()
    {
        // Lista no universal que conserva el id de un Cliente empresarial de su cartera dado de baja después: está dentro
        // del ámbito de quien carga, así que nombrarlo no revela nada de fuera (Codex sobre 8ebc4a79d, MEDIO rechazado).
        var (escenario, _, baja) = EscenarioConBaja();
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Nombre Nuevo S.A.", CifDeBaja, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);

        var resultado = await escenario.Handler(Cartera(clientes: [baja.Id]), AutoridadCargaMasiva.Acotada)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
    }

    [Fact]
    public async Task Administrador_con_el_CIF_de_una_Empresa_dada_de_baja_sigue_viendo_el_error_de_baja()
    {
        var (escenario, _, _) = EscenarioConBaja();
        var plan = EscenarioImportacionCombinada.Plan(clientes:
            [new ClienteImportadoDto("Nombre Nuevo S.A.", CifDeBaja, EsCritico: false, YaExiste: false, Fila: 2, Cnae: "43.21", OrganizacionSpa: "No tiene SPA")]);

        var resultado = await escenario.Handler(null, AutoridadCargaMasiva.Total)
            .Handle(new Application.Importacion.Commands.EjecutarImportacionCombinada.EjecutarImportacionCombinadaCommand(plan, false), default);

        resultado.EsExitoso.Should().BeFalse();
        resultado.Error.Codigo.Should().Be("Empresa.CifDeBaja");
    }

    /// <summary>
    /// RIESGO DECLARADO, aceptado por Chris el 2026-11-02 para la plantilla combinada (y el 2026-11-03 para la genérica, ver
    /// <see cref="EjecutarImportacionAmbitoCargaMasivaTests"/>): al confirmar, lo que existe fuera del ámbito se omite («fuera
    /// de tu ámbito») y lo inexistente se crea, así que el resultado distingue ambos mundos. Es inherente a la clave única (el
    /// alta unitaria falla por duplicado igual). Este test fija el comportamiento medido; si se decide otro diseño, se cambia a
    /// propósito.
    /// </summary>
    [Fact]
    public async Task La_confirmacion_distingue_un_Trabajador_existente_fuera_de_ambito_de_uno_inexistente_riesgo_declarado()
    {
        var (existente, _, _, proveedora1) = Escenario();
        existente.TrabajadorRepositorio.Trabajadores.Add(CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(proveedora1.Id, "Otra", "Persona", "99999999R"));
        existente.TrabajadoresContexto.ListaTrabajadores.AddRange(existente.TrabajadorRepositorio.Trabajadores);
        var (inexistente, _, _, proveedora2) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(trabajadores: [Trabajador()]);

        var conExistente = await existente.EjecutarAsync(plan, alcance: Cartera(empresas: [proveedora1.Id]), autoridad: AutoridadCargaMasiva.Acotada);
        var sinExistente = await inexistente.EjecutarAsync(plan, alcance: Cartera(empresas: [proveedora2.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        conExistente.Omitidos.Should().ContainSingle().Which.Motivo.Should().Contain("fuera de tu ámbito");
        sinExistente.TrabajadoresCreados.Should().Be(1);
    }

    /// <summary>La Empresa citada se autoriza antes de actualizar un Trabajador con un DNI conocido.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Trabajador_con_Empresa_ausente_o_fuera_de_cartera_se_omite_con_el_mismo_motivo(bool existeEmpresaCitada)
    {
        var (escenario, dentro, _, proveedora) = Escenario();
        if (!existeEmpresaCitada)
            escenario.EmpresaRepositorio.Empresas.Remove(proveedora);
        var trabajador = CaeManager.Domain.Trabajadores.Trabajador.DeEmpresa(dentro.Id, "Lucía", "Fernández", "99999999R", email: "viejo@x.es");
        escenario.TrabajadoresContexto.ListaTrabajadores.Add(trabajador);
        var plan = EscenarioImportacionCombinada.Plan(trabajadores:
            [new TrabajadorImportadoDto(Proveedora, "Lucía", "Fernández", "99999999R", null, "nuevo@x.es", YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true, autoridad: AutoridadCargaMasiva.Acotada,
            alcance: Cartera(trabajadores: [trabajador.Id]));

        resultado.Omitidos.Should().ContainSingle().Which.Should().Be(new ItemImportacionDto(
            "Trabajadores", 2, "Lucía Fernández (99999999R)", AmbitoCargaMasiva.Motivo("La empresa de este trabajador")));
        resultado.TrabajadoresActualizados.Should().Be(0);
        trabajador.Email.Should().Be("viejo@x.es");
    }

    /// <summary>
    /// Un Cliente empresarial fuera del ámbito y uno que no existe llegan igual al plan (descartados al analizar) y
    /// tienen que dar el mismo resultado al escribir: mismo aviso, mismos recuentos y ninguna Relación Empresarial
    /// cerrada, también si la Empresa ya tenía una vigente con el de fuera.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_Reemplazar_un_Cliente_descartado_fuera_de_cartera_da_el_mismo_resultado_que_uno_inexistente(bool conRelacionVisible)
    {
        async Task<(ResultadoImportacionCombinadaDto Resultado, EscenarioImportacionCombinada Escenario)> EjecutarAsync(bool existeFuera)
        {
            var (escenario, dentro, fuera, proveedora) = Escenario();
            if (conRelacionVisible)
                escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, dentro.Id, DateTime.UtcNow));
            if (existeFuera)
                escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, fuera.Id, DateTime.UtcNow));
            else
                escenario.EmpresaRepositorio.Empresas.Remove(fuera);
            escenario.Relaciones.Permitir = true;
            var plan = EscenarioImportacionCombinada.Plan(empresas:
                [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2, [ClienteFuera])]);

            return (await escenario.EjecutarAsync(plan, reemplazar: true, autoridad: AutoridadCargaMasiva.Acotada,
                alcance: Cartera(clientes: [dentro.Id], empresas: [proveedora.Id])), escenario);
        }

        var deFuera = await EjecutarAsync(existeFuera: true);
        var inexistente = await EjecutarAsync(existeFuera: false);

        deFuera.Escenario.Relaciones.Cerradas.Should().BeEmpty();
        inexistente.Escenario.Relaciones.Cerradas.Should().BeEmpty();
        deFuera.Resultado.Advertencias.Should().ContainSingle();
        deFuera.Resultado.EmpresasActualizadas.Should().Be(0);
        deFuera.Resultado.Should().BeEquivalentTo(inexistente.Resultado, o => o.WithStrictOrdering());
    }

    [Theory]
    [InlineData(AutoridadCargaMasiva.Total)]
    [InlineData(AutoridadCargaMasiva.Acotada)]
    public async Task Con_acceso_total_o_cartera_universal_se_conserva_la_causal_de_referencia_ausente(AutoridadCargaMasiva autoridad)
    {
        const string clienteAusente = "Cliente Ausente S.A.";
        const string empresaAusente = "Empresa Ausente S.L.";
        var (escenario, dentro, fuera, proveedora) = Escenario();
        escenario.RelacionesExistentes.Add(RelacionEmpresarial.Crear(proveedora.Id, dentro.Id, DateTime.UtcNow));
        escenario.Relaciones.Permitir = true;
        var plan = EscenarioImportacionCombinada.Plan(
            empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [ClienteFuera, clienteAusente], YaExiste: true, Fila: 2)],
            centros:
            [
                new CentroImportadoDto("Planta Nueva", clienteAusente, Proveedora, null, null, null, null, YaExiste: false, Fila: 2),
                new CentroImportadoDto("Planta Sur", ClienteDentro, empresaAusente, null, null, null, null, YaExiste: false, Fila: 3),
            ],
            trabajadores: [Trabajador() with { RazonSocialEmpresa = empresaAusente }]);

        var resultado = await escenario.EjecutarAsync(plan, reemplazar: true,
            alcance: new CarteraUniversalConListaExplicita([dentro.Id, fuera.Id]), autoridad: autoridad);

        resultado.Omitidos.Should().Equal(
            new ItemImportacionDto("Empresas", 2, Proveedora, $"No se encontró el Cliente \"{clienteAusente}\" (ni en el sistema ni en la hoja Clientes de este archivo)."),
            new ItemImportacionDto("Centros", 2, "Planta Nueva", $"No se encontró el Cliente \"{clienteAusente}\" (ni en el sistema ni en la hoja Clientes de este archivo)."),
            new ItemImportacionDto("Centros", 3, "Planta Sur", $"No se encontró la empresa \"{empresaAusente}\" (ni en el sistema ni en la hoja Empresas de este archivo)."),
            new ItemImportacionDto("Trabajadores", 2, "Lucía Fernández (99999999R)", $"No se encontró la empresa \"{empresaAusente}\" (ni en el sistema ni en la hoja Empresas de este archivo)."));
        resultado.EmpresasActualizadas.Should().Be(0);
        escenario.Relaciones.Cerradas.Should().BeEmpty();
        escenario.Relaciones.Agregadas.Should().BeEmpty();
    }

    [Fact]
    public async Task Una_homonima_fuera_de_ambito_que_solo_difiere_en_mayusculas_no_cambia_el_resultado_para_el_Coordinador()
    {
        var (conGemela, _, _, proveedora1) = Escenario();
        conGemela.EmpresaRepositorio.Empresas.Add(new Empresa(Proveedora.ToUpperInvariant()));
        var (sinGemela, _, _, proveedora2) = Escenario();
        var plan = EscenarioImportacionCombinada.Plan(empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2)]);

        var con = await conGemela.EjecutarAsync(plan, alcance: Cartera(empresas: [proveedora1.Id]), autoridad: AutoridadCargaMasiva.Acotada);
        var sin = await sinGemela.EjecutarAsync(plan, alcance: Cartera(empresas: [proveedora2.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        con.Omitidos.Should().BeEmpty("la gemela de fuera del ámbito no puede hacer que el Coordinador vea «varias empresas»");
        con.Should().BeEquivalentTo(sin);
    }

    [Fact]
    public async Task Dos_homonimas_dentro_del_ambito_siguen_siendo_ambiguas()
    {
        var (escenario, _, _, proveedora) = Escenario();
        var gemela = new Empresa(Proveedora.ToUpperInvariant());
        escenario.EmpresaRepositorio.Empresas.Add(gemela);
        var plan = EscenarioImportacionCombinada.Plan(empresas: [new EmpresaCombinadaImportadaDto(Proveedora, [], YaExiste: true, Fila: 2)]);

        var resultado = await escenario.EjecutarAsync(plan, alcance: Cartera(empresas: [proveedora.Id, gemela.Id]), autoridad: AutoridadCargaMasiva.Acotada);

        resultado.Omitidos.Should().ContainSingle("quien ve las dos sí debe saber que son ambiguas");
    }
}
