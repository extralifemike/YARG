using System;
using YARG.Audio.BASS;

namespace YARG.Settings.Types
{
    /// <summary>
    /// The input Real Guitar listens to: automatic (the Real Tone Cable), a Windows input, or an ASIO input channel.
    /// </summary>
    public class RealGuitarInputSetting : DropdownSetting<string>
    {
        public RealGuitarInputSetting(string value, Action<string> onChange = null)
            : base(value ?? RealGuitarInputs.AUTO, onChange, localizable: false)
        {
        }

        public override void UpdateValues()
        {
            _possibleValues.Clear();
            try
            {
                _possibleValues.AddRange(RealGuitarInputs.List());
            }
            catch (Exception)
            {
                // Audio isn't set up yet (the list is filled again once it is)
                _possibleValues.Add(RealGuitarInputs.AUTO);
            }

            // Keep a choice whose device is unplugged right now, so it isn't lost
            if (Value != null && !_possibleValues.Contains(Value))
            {
                _possibleValues.Add(Value);
            }
        }

        public override bool ValueEquals(string value) => string.Equals(Value, value, StringComparison.Ordinal);

        public override string ValueToString(string value) => RealGuitarInputs.DisplayName(value);
    }
}
