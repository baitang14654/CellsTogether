namespace DeadCellsMultiplayerMod;

// #7867 increments Hand.superCharges before #7839 displays the new
// amount. #12052 delegates the increment to the primary hand on that
// side. A full pose can have advanced either value before the commit.
internal readonly record struct ShoulderCharge(bool Right,bool Secondary,int Hand,int Display)
{
    private const int Tag=0x234a100;
    internal int Code=>Tag|(Right?32:0)|(Secondary?16:0)|(Hand<<2)|Display;
    internal bool Valid=>Hand>=0 && Hand<=(Secondary?3:2) && Display is >=0 and <=3;
    internal static bool Read(int? data,bool right,bool secondary,out ShoulderCharge charge)
    {
        charge=default;
        if(data is not int key)return false;
        var candidate=new ShoulderCharge(right,secondary,(key>>2)&3,key&3);
        if(!candidate.Valid || candidate.Code!=key)return false;
        charge=candidate;
        return true;
    }
}
