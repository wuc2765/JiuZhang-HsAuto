using System;
using System.Collections.Generic;

namespace HsAuto.Core.Automation;

public static class GoldStudioDeckTemplates
{
	public static IReadOnlyList<GoldStudioDeckTemplate> All { get; } = Array.AsReadOnly(new GoldStudioDeckTemplate[11]
	{
		new GoldStudioDeckTemplate("核心死亡骑士", "AAECAfHhBASoigTJngbtnwev5AcNhuQEkOQEkeQEhfYEh/YEsvcEs/cErqEF1J4G1uUG4OUGpJIHrLAHAAA="),
		new GoldStudioDeckTemplate("核心恶魔猎手", "AAECAea5AwSongamkgen3weR8QcNgIUEg58Etp8E0p8E1J8Es6AEtKAE7KAEv/gF4fgFrrAHj/EHkPEHAAA="),
		new GoldStudioDeckTemplate("核心德鲁伊", "AAECAZICAv/TBOvkBw6HnwSunwTZnwS4oASA1ASB1ASn1AS/+AXFzgbV8watkgfJrAeT8QfA8QcAAA=="),
		new GoldStudioDeckTemplate("核心猎人", "AAECAR8G458E5J8EmKAEg+YGrpIHq98HDKmfBKqfBKSgBLugBInUBKDUBKPUBOD4BYTmBq+SB5jxB6H9BwAA"),
		new GoldStudioDeckTemplate("核心法师", "AAECAf0EBuefBOifBJegBNuhBcisB+qsBwz8ngT9ngT+ngTx0wTTngaF5ga7lAfLrQeLsQeT2geA4AeG4AcAAA=="),
		new GoldStudioDeckTemplate("核心圣骑士", "AAECAZ8FBKiKBO2fBPSqB7f2Bw2cnwTrnwTunwTJoATWoASS1ASU9QW0nga1ngaGowaH5gad8gbQ6gcAAA=="),
		new GoldStudioDeckTemplate("核心牧师", "AAECAa0GBPCfBPGfBJ2gBKjfBw2EnwSFnwS+nwSe1ASYpAX06wWC7AWN5gbSrwfTrweO8QeU8Qe49gcAAA=="),
		new GoldStudioDeckTemplate("核心潜行者", "AAECAaIHBJWfBJegBI+tB4jZBw2RnwSSnwT1nwT3nwTuoAS/+AXZogaMrQf7rQev3we/8gfD8gfd+wcAAA=="),
		new GoldStudioDeckTemplate("核心萨满祭司", "AAECAaoIBOjmBq/jB/HjB+b9Bw2MnwSvnwT5nwT7nwT9nwSf1ATTngbTvgbt5gbLrQf8rQexsAe59gcAAA=="),
		new GoldStudioDeckTemplate("核心术士", "AAECAf0GAoWgBJegBA6PnwSxnwSCoASDoASEoATnoATEngbh5gbEkgfFkgfGkgeTrQet3wfF8QcAAA=="),
		new GoldStudioDeckTemplate("核心战士", "AAECAQcEqIoEi6AEo6AE6OYGDZ+fBIagBI2gBI7UBI/UBJDUBJzUBOPmBpStB/2tB4GuB+3jB+jkBwAA")
	});
}
