using CaeManager.Application.Importacion;
using CaeManager.Domain.Documentos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Importacion;

/// <summary>
/// Contrato «nada se descarta en silencio» (Project-Hydra-Negocio/tecnico/IMPORTACION.md § 3 bis, ratificado
/// por DCR-12 decisión B, propietario 2026-08-24): ninguna fila de un flujo
/// soportado puede desaparecer sin quedar registrada en <c>Omitidos</c> con
/// hoja, descripción y motivo concreto.
///
/// Un test por causal, no una comprobación genérica: la decisión instruye
/// explícitamente no uniformizar las ramas, así que cada test exige el motivo
/// **de su rama** y no se conformaría con un mensaje común. Cada uno comprueba
/// además que no se escribió nada para la fila omitida — contar entradas en
/// <c>Omitidos</c> sin mirar el repositorio no observaría la mitad del contrato.
/// </summary>
public class EjecutarImportacionOmitidosTests
{
    [Fact]
    public async Task Trabajador_cuya_empresa_no_se_resuelve_queda_registrado_nombrando_la_empresa()
    {
        var escenario = new EscenarioImportacion();
        var plan = EscenarioImportacion.Plan(trabajadores:
        [
            new TrabajadorImportadoDto(
                EscenarioImportacion.EmpresaDesconocida, "Lucía", "Fernández",
                EscenarioImportacion.DniConocido, null, null, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Empleados");
        omitido.Descripcion.Should().Contain(EscenarioImportacion.DniConocido);
        omitido.Motivo.Should().Contain(EscenarioImportacion.EmpresaDesconocida);
        omitido.Motivo.Should().Contain("no pudo crearse");

        escenario.TrabajadorRepositorio.Trabajadores.Should().BeEmpty();
        resultado.TrabajadoresCreados.Should().Be(0);
    }

    [Fact]
    public async Task Documento_cuyo_trabajador_no_se_resuelve_queda_registrado_nombrando_el_DNI()
    {
        var escenario = new EscenarioImportacion().ConTipoDocumentoExistente();
        var plan = EscenarioImportacion.Plan(documentos:
        [
            new DocumentoImportadoDto(
                EscenarioImportacion.DniDesconocido, EscenarioImportacion.TipoDocumentoConocido,
                new DateOnly(2026, 2, 1), YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Empleados");
        omitido.Descripcion.Should().Contain(EscenarioImportacion.DniDesconocido);
        omitido.Motivo.Should().Contain(EscenarioImportacion.DniDesconocido);
        omitido.Motivo.Should().Contain("no tiene a quién asociarse");

        escenario.DocumentoRepositorio.Documentos.Should().BeEmpty();
        resultado.DocumentosCreados.Should().Be(0);
    }

    [Fact]
    public async Task Al_confirmar_solo_se_crean_documentos_de_tipos_activos_de_trabajador()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente().ConTipoDocumentoExistente();
        var archivado = new TipoDocumento("Tipo anterior", null, false, 2, AmbitoAplicacion.Trabajador);
        archivado.Archivar(null);
        var deEmpresa = new TipoDocumento("Tipo de empresa", null, false, 3, AmbitoAplicacion.Empresa);
        escenario.TiposDocumentoContexto.ListaTiposDocumento.AddRange([archivado, deEmpresa]);
        var emision = new DateOnly(2025, 1, 1);
        var plan = EscenarioImportacion.Plan(documentos:
        [
            new DocumentoImportadoDto(EscenarioImportacion.DniConocido, archivado.Nombre, emision, false, "Documentos", 2),
            new DocumentoImportadoDto(EscenarioImportacion.DniConocido, deEmpresa.Nombre, emision, false, "Documentos", 3),
            new DocumentoImportadoDto(EscenarioImportacion.DniConocido, EscenarioImportacion.TipoDocumentoConocido, emision, false, "Documentos", 4),
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Select(o => o.Fila).Should().Equal(2, 3);
        resultado.Omitidos.Select(o => o.Motivo).Should().OnlyHaveUniqueItems();
        resultado.DocumentosCreados.Should().Be(1);
        escenario.DocumentoRepositorio.Documentos.Should().ContainSingle().Which.TipoDocumentoId.Should().Be(escenario.TipoDocumentoExistente!.Id);
    }

    [Fact]
    public async Task Documento_con_un_tipo_que_no_existe_en_el_catalogo_queda_registrado_nombrando_el_tipo()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente();
        var plan = EscenarioImportacion.Plan(documentos:
        [
            new DocumentoImportadoDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.TipoDocumentoInexistente,
                new DateOnly(2026, 2, 1), YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Empleados");
        omitido.Descripcion.Should().Contain(EscenarioImportacion.TipoDocumentoInexistente);
        omitido.Motivo.Should().Contain(EscenarioImportacion.TipoDocumentoInexistente);
        omitido.Motivo.Should().Contain("no existe en el catálogo");

        escenario.DocumentoRepositorio.Documentos.Should().BeEmpty();
        resultado.DocumentosCreados.Should().Be(0);
    }

    [Fact]
    public async Task Asignacion_cuyo_trabajador_no_se_resuelve_queda_registrada_nombrando_el_DNI()
    {
        var escenario = new EscenarioImportacion().ConCentroExistente();
        var plan = EscenarioImportacion.Plan(asignaciones:
        [
            new AsignacionImportadaDto(
                EscenarioImportacion.DniDesconocido, EscenarioImportacion.CentroConocido, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Asignaciones");
        omitido.Descripcion.Should().Contain(EscenarioImportacion.DniDesconocido);
        omitido.Motivo.Should().Contain(EscenarioImportacion.DniDesconocido);

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
        resultado.AsignacionesCreadas.Should().Be(0);
    }

    /// <summary>
    /// El caso que el E2E congelaba como pérdida silenciosa: el Centro venía en
    /// Centros_Plataformas de este mismo archivo pero no pudo crearse (Fase 10 le
    /// exige una Empresa que la plantilla no recoge). DCR-12 B exige distinguirlo
    /// del Centro que el archivo ni siquiera menciona.
    /// </summary>
    [Fact]
    public async Task Asignacion_cuyo_centro_venia_en_el_archivo_pero_no_pudo_crearse_lo_dice_asi()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente();
        var plan = EscenarioImportacion.Plan(
            clientesCentros: [EscenarioImportacion.CentroDeclaradoEnElArchivo()],
            asignaciones:
            [
                new AsignacionImportadaDto(
                    EscenarioImportacion.DniConocido, EscenarioImportacion.CentroDeclaradoNoCreado, YaExiste: false)
            ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos
            .Should().ContainSingle(o => o.Hoja == "Asignaciones").Subject;
        omitido.Descripcion.Should().Contain(EscenarioImportacion.DniConocido);
        omitido.Descripcion.Should().Contain(EscenarioImportacion.CentroDeclaradoNoCreado);
        omitido.Motivo.Should().Contain(EscenarioImportacion.CentroDeclaradoNoCreado);
        omitido.Motivo.Should().Contain("venía en la hoja Centros_Plataformas");

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
        resultado.AsignacionesCreadas.Should().Be(0);
    }

    [Fact]
    public async Task Asignacion_cuyo_centro_el_archivo_no_declara_lo_dice_con_otro_motivo()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente();
        var plan = EscenarioImportacion.Plan(asignaciones:
        [
            new AsignacionImportadaDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.CentroNoDeclarado, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Asignaciones");
        omitido.Motivo.Should().Contain(EscenarioImportacion.CentroNoDeclarado);
        omitido.Motivo.Should().Contain("no lo declara en la hoja Centros_Plataformas");
        omitido.Motivo.Should().NotContain("venía en la hoja Centros_Plataformas");

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
    }

    /// <summary>
    /// Tercera causal de la misma rama: el Centro sí existía cuando se analizó el
    /// archivo y ha dejado de existir antes de confirmar. A ese no se le puede decir
    /// que «no pudo crearse», porque nunca se prometió crearlo.
    /// </summary>
    [Fact]
    public async Task Asignacion_cuyo_centro_existia_al_analizar_y_ya_no_lo_dice_asi()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente();
        var plan = EscenarioImportacion.Plan(
            clientesCentros: [EscenarioImportacion.CentroDeclaradoEnElArchivo(yaExisteCentro: true)],
            asignaciones:
            [
                new AsignacionImportadaDto(
                    EscenarioImportacion.DniConocido, EscenarioImportacion.CentroDeclaradoNoCreado, YaExiste: false)
            ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle(o => o.Hoja == "Asignaciones").Subject;
        omitido.Motivo.Should().Contain("existía al analizar el archivo pero ya no existe al confirmar");
        omitido.Motivo.Should().NotContain("no pudo crearse");

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
    }

    /// <summary>
    /// El análisis no deduplica pares (trabajador, centro) repetidos dentro de la
    /// propia hoja Asignaciones —se recorre por filas y dos filas del mismo
    /// trabajador dan el mismo par—, así que el plan promete dos altas y solo cabe
    /// una. La segunda se registra con SU causal, no con la de la reaparición entre
    /// analizar y confirmar, que sería un motivo falso.
    /// </summary>
    [Fact]
    public async Task Asignacion_repetida_dentro_del_mismo_archivo_se_registra_con_su_propia_causal()
    {
        var escenario = new EscenarioImportacion().ConTrabajadorExistente().ConCentroExistente();
        var filaRepetida = new AsignacionImportadaDto(
            EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false);
        var plan = EscenarioImportacion.Plan(asignaciones: [filaRepetida, filaRepetida]);

        var resultado = await escenario.EjecutarAsync(plan);

        // La primera sí se crea; solo la segunda se omite.
        resultado.AsignacionesCreadas.Should().Be(1);
        escenario.AsignacionRepositorio.Asignaciones.Should().ContainSingle();

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Motivo.Should().Contain("ya venía antes en este mismo archivo");
        omitido.Motivo.Should().NotContain("al analizar");
    }

    [Fact]
    public async Task Empresa_que_el_plan_prometia_crear_y_ya_existe_al_confirmar_queda_registrada()
    {
        var escenario = new EscenarioImportacion().ConEmpresaExistente();
        var plan = EscenarioImportacion.Plan(
            empresas: [new EmpresaImportadaDto(EscenarioImportacion.EmpresaConocida, YaExiste: false)]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Motivo.Should().Contain("ya existía al confirmar");
        escenario.EmpresaRepositorio.Empresas.Should().BeEmpty();
        resultado.EmpresasCreadas.Should().Be(0);
    }

    [Fact]
    public async Task Trabajador_que_el_plan_prometia_crear_y_ya_existe_al_confirmar_queda_registrado()
    {
        var escenario = new EscenarioImportacion().ConEmpresaExistente().ConTrabajadorExistente();
        var plan = EscenarioImportacion.Plan(trabajadores:
        [
            new TrabajadorImportadoDto(
                EscenarioImportacion.EmpresaConocida, "Marta", "Ruiz",
                EscenarioImportacion.DniConocido, null, null, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Motivo.Should().Contain("Ya existía un trabajador con el DNI");
        escenario.TrabajadorRepositorio.Trabajadores.Should().BeEmpty();
        resultado.TrabajadoresCreados.Should().Be(0);
    }

    [Fact]
    public async Task Documento_que_el_plan_prometia_crear_y_ya_existe_al_confirmar_queda_registrado()
    {
        var escenario = new EscenarioImportacion()
            .ConTrabajadorExistente().ConTipoDocumentoExistente().ConDocumentoExistente();
        var plan = EscenarioImportacion.Plan(documentos:
        [
            new DocumentoImportadoDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.TipoDocumentoConocido,
                new DateOnly(2026, 2, 1), YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Motivo.Should().Contain("ya tenía un documento de tipo");
        escenario.DocumentoRepositorio.Documentos.Should().BeEmpty();
        resultado.DocumentosCreados.Should().Be(0);
    }

    /// <summary>
    /// La plantilla de Documentos tiene una sola hoja, «Documentos»: un documento
    /// suyo que se omite al escribir se reporta en esa hoja, no en «Empleados»
    /// (la hoja de trabajadores de la CAE completa, antes fija en las cuatro
    /// ramas). Una rama por caso, cada una con su motivo.
    /// </summary>
    [Theory]
    [InlineData("trabajador no resuelto", "no tiene a quién asociarse")]
    [InlineData("tipo inexistente", "no existe en el catálogo")]
    [InlineData("ya existe al confirmar", "ya tenía un documento de tipo")]
    public async Task Documento_de_la_plantilla_de_Documentos_se_omite_en_su_propia_hoja(string caso, string motivo)
    {
        var escenario = new EscenarioImportacion();
        var dni = EscenarioImportacion.DniConocido;
        var tipo = EscenarioImportacion.TipoDocumentoConocido;
        switch (caso)
        {
            case "trabajador no resuelto":
                escenario.ConTipoDocumentoExistente();
                dni = EscenarioImportacion.DniDesconocido;
                break;
            case "tipo inexistente":
                escenario.ConTrabajadorExistente();
                tipo = EscenarioImportacion.TipoDocumentoInexistente;
                break;
            default:
                escenario.ConTrabajadorExistente().ConTipoDocumentoExistente().ConDocumentoExistente();
                break;
        }
        var plan = EscenarioImportacion.Plan(documentos:
            [new DocumentoImportadoDto(dni, tipo, new DateOnly(2026, 2, 1), YaExiste: false, Hoja: "Documentos")]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Documentos");
        omitido.Motivo.Should().Contain(motivo);
        escenario.DocumentoRepositorio.Documentos.Should().BeEmpty();
    }

    /// <summary>
    /// Las cuatro ramas de deduplicación NO son omisiones: el análisis ya anunció
    /// la reutilización marcando la fila <c>YaExiste</c>, y la vista previa no la
    /// contó como "Crear …". Reimportar el mismo archivo debe seguir dando cero
    /// omitidos — si no, una reimportación legítima llenaría la pantalla final de
    /// avisos que el usuario no puede accionar.
    /// </summary>
    [Fact]
    public async Task Lo_que_el_analisis_anuncio_como_ya_existente_no_genera_ningun_omitido()
    {
        var escenario = new EscenarioImportacion()
            .ConEmpresaExistente()
            .ConTrabajadorExistente()
            .ConCentroExistente()
            .ConTipoDocumentoExistente()
            .ConDocumentoExistente()
            .ConAsignacionActivaExistente();

        var plan = EscenarioImportacion.Plan(
            empresas: [new EmpresaImportadaDto(EscenarioImportacion.EmpresaConocida, YaExiste: true)],
            trabajadores:
            [
                new TrabajadorImportadoDto(
                    EscenarioImportacion.EmpresaConocida, "Marta", "Ruiz",
                    EscenarioImportacion.DniConocido, null, null, YaExiste: true)
            ],
            documentos:
            [
                new DocumentoImportadoDto(
                    EscenarioImportacion.DniConocido, EscenarioImportacion.TipoDocumentoConocido,
                    new DateOnly(2026, 2, 1), YaExiste: true)
            ],
            asignaciones:
            [
                new AsignacionImportadaDto(
                    EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: true)
            ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().BeEmpty();
        escenario.EmpresaRepositorio.Empresas.Should().BeEmpty();
        escenario.TrabajadorRepositorio.Trabajadores.Should().BeEmpty();
        escenario.DocumentoRepositorio.Documentos.Should().BeEmpty();
        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
    }

    /// <summary>
    /// La otra mitad de la rama de deduplicación: el plan SÍ prometió crear la
    /// Asignación (<c>YaExiste: false</c>) y al confirmar ya existía. Ahí la
    /// pantalla final diría "1 nueva" y confirmaría "0" sin explicación, así que
    /// el contrato exige registrarlo aunque no se escriba nada.
    /// </summary>
    [Fact]
    public async Task Lo_que_el_plan_prometia_crear_y_ya_existe_al_confirmar_queda_registrado()
    {
        var escenario = new EscenarioImportacion()
            .ConTrabajadorExistente()
            .ConCentroExistente()
            .ConAsignacionActivaExistente();

        var plan = EscenarioImportacion.Plan(asignaciones:
        [
            new AsignacionImportadaDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Asignaciones");
        omitido.Motivo.Should().Contain("ya estaba asignado");
        omitido.Motivo.Should().Contain("no lo estaba al analizar");

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
        resultado.AsignacionesCreadas.Should().Be(0);
    }

    /// <summary>
    /// DEC-19 (REC-064): a diferencia de una asignación ACTIVA (arriba, que se
    /// reutiliza), una asignación ya CERRADA cuyo rango solapa la fecha de
    /// alta de hoy no tiene nada que reutilizar — es la contradicción de
    /// datos que la auditoría del Módulo 5 (hallazgo #5) dejó sin cerrar.
    /// </summary>
    [Fact]
    public async Task Una_asignacion_ya_cerrada_cuyo_rango_solapa_hoy_se_omite_con_causal_propia()
    {
        var escenario = new EscenarioImportacion()
            .ConTrabajadorExistente()
            .ConCentroExistente()
            .ConAsignacionCerradaSolapadaExistente();

        var plan = EscenarioImportacion.Plan(asignaciones:
        [
            new AsignacionImportadaDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        var omitido = resultado.Omitidos.Should().ContainSingle().Subject;
        omitido.Hoja.Should().Be("Asignaciones");
        omitido.Motivo.Should().Contain("solapa");

        escenario.AsignacionRepositorio.Asignaciones.Should().BeEmpty();
        resultado.AsignacionesCreadas.Should().Be(0);
    }

    /// <summary>
    /// Regresión de una revisión adversarial (Codex, REC-064): una Asignación
    /// de rango vacío no ocupó ningún día y no debe bloquear el alta real que
    /// la importación intenta crear para el mismo par.
    /// </summary>
    [Fact]
    public async Task Una_asignacion_de_rango_vacio_no_bloquea_el_alta_de_la_importacion()
    {
        var escenario = new EscenarioImportacion()
            .ConTrabajadorExistente()
            .ConCentroExistente()
            .ConAsignacionVaciaExistente();

        var plan = EscenarioImportacion.Plan(asignaciones:
        [
            new AsignacionImportadaDto(
                EscenarioImportacion.DniConocido, EscenarioImportacion.CentroConocido, YaExiste: false)
        ]);

        var resultado = await escenario.EjecutarAsync(plan);

        resultado.Omitidos.Should().BeEmpty();
        escenario.AsignacionRepositorio.Asignaciones.Should().ContainSingle();
        resultado.AsignacionesCreadas.Should().Be(1);
    }
}
