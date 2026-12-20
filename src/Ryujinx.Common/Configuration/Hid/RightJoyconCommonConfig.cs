namespace Ryujinx.Common.Configuration.Hid
{
    public class RightJoyconCommonConfig<TButton>
    {
        public TButton ButtonPlus { get; set; }
        // [OpenPak, HOME Menu work] The console's HOME button (HOME Menu sessions).
        public TButton ButtonHome { get; set; }
        public TButton ButtonR { get; set; }
        public TButton ButtonZr { get; set; }
        public TButton ButtonSl { get; set; }
        public TButton ButtonSr { get; set; }
        public TButton ButtonX { get; set; }
        public TButton ButtonB { get; set; }
        public TButton ButtonY { get; set; }
        public TButton ButtonA { get; set; }
    }
}
