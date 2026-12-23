namespace DoomsMagic;

record Attempt(Step Step,byte[] Pixels,int Process)
{
    public bool Repeats(Attempt other)
    {
        var b=other.Step;
        if (Process!=other.Process || Step.Action!=b.Action || Step.Text!=b.Text ||
            Math.Sign(Step.Pixels??0)!=Math.Sign(b.Pixels??0) || Math.Abs((Step.X??0)-(b.X??0))>=.015 ||
            Math.Abs((Step.Y??0)-(b.Y??0))>=.015 || Pixels.Length==0 || Pixels.Length!=other.Pixels.Length) return false;
        int changed=0;
        for (int i=0;i<Pixels.Length;i++)
            if (Math.Abs(Pixels[i]-other.Pixels[i])>12) changed++;
        return changed*100<Pixels.Length;
    }
}
