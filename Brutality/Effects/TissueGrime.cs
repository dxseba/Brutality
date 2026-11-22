namespace Meitou.Brutality.Effects;

/// <summary>
/// Blood and grime over exposed insides: smeared fresh blood, dark clots, wet dark patches and fine spatter, from a 3D value noise in the
/// mesh's own space (so it stays put on the tissue as it moves). Shared by the character tissue shader and the bowel pass.
/// </summary>
internal static class TissueGrime
{
    /// <summary>GLSL: <c>brutalityGrime(inout vec3 albedo, inout float gloss, vec3 p, float amount, float cut)</c>. <c>p</c> is in metres,
    /// <c>amount</c> 0..1, <c>cut</c> 1 on a section face (more pooled blood) and 0 on an organ's surface.</summary>
    internal const string Functions = """

        float brutalityGrimeHash(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.zyx + 31.32);
            return fract((p.x + p.y) * p.z);
        }

        float brutalityGrimeNoise(vec3 p)
        {
            vec3 i = floor(p);
            vec3 w = fract(p);
            w = w * w * (3.0 - 2.0 * w);
            float a = mix(mix(brutalityGrimeHash(i), brutalityGrimeHash(i + vec3(1, 0, 0)), w.x),
                          mix(brutalityGrimeHash(i + vec3(0, 1, 0)), brutalityGrimeHash(i + vec3(1, 1, 0)), w.x), w.y);
            float b = mix(mix(brutalityGrimeHash(i + vec3(0, 0, 1)), brutalityGrimeHash(i + vec3(1, 0, 1)), w.x),
                          mix(brutalityGrimeHash(i + vec3(0, 1, 1)), brutalityGrimeHash(i + vec3(1)), w.x), w.y);
            return mix(a, b, w.z);
        }

        float brutalityGrimeFbm(vec3 p)
        {
            return 0.5 * brutalityGrimeNoise(p) + 0.3 * brutalityGrimeNoise(p * 2.03 + 7.1) + 0.2 * brutalityGrimeNoise(p * 4.11 + 13.7);
        }

        void brutalityGrime(inout vec3 albedo, inout float gloss, vec3 p, float amount, float cut)
        {
            if (amount <= 0.0) return;
            // The tissue's own hue, deepened: red tissue bleeds dark red, a hiver's green tissue its own fluid.
            vec3 hue = albedo / max(max(albedo.r, max(albedo.g, albedo.b)), 1e-3);
            vec3 blood = hue * hue * 0.19;

            // Wet dark patches: broad, soft, glossy.
            float patches = smoothstep(0.36, 0.62, brutalityGrimeFbm(p * 7.0 + 11.0)) * amount;
            albedo *= 1.0 - 0.34 * patches;
            gloss = mix(gloss, 0.62, 0.5 * patches);

            // Smeared fresh blood, heavier on the cut face where it pools.
            float smearField = brutalityGrimeFbm(p * vec3(16.0, 10.0, 16.0) + 3.7);
            float smear = smoothstep(mix(0.47, 0.42, cut), mix(0.6, 0.56, cut), smearField) * amount;
            albedo = mix(albedo, blood * 1.7, 0.85 * smear);
            gloss = mix(gloss, 0.8, smear);

            // Clots: darker, matte lumps gathered inside the smears.
            float lumps = smoothstep(0.62, 0.8, brutalityGrimeNoise(p * 34.0 + 5.3));
            float clot = lumps * smoothstep(0.4, 0.56, smearField) * amount;
            albedo = mix(albedo, blood * 0.42, 0.9 * clot);
            gloss = mix(gloss, 0.14, clot);

            // Fine spatter.
            float spatter = smoothstep(0.83, 0.9, brutalityGrimeNoise(p * 55.0 + 17.0)) * amount * (0.75 + 0.25 * cut);
            albedo = mix(albedo, blood, 0.7 * spatter);
        }

        """;
}
