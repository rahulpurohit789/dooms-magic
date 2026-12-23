namespace DoomsMagic;

/// The Voice page of the settings window: spoken replies, the ElevenLabs key, the voice and its model.
sealed class VoicePreferences : DockPanel
{
    public const string PreviewText = "Hello, this is Doom's Magic. I’m ready when you are.";
    static readonly (string Title,string Id)[] Models =
    {
        ("Flash v2.5","eleven_flash_v2_5"),
        ("Multilingual v2","eleven_multilingual_v2"),
        ("Turbo v2.5","eleven_turbo_v2_5")
    };

    readonly SpeechOutput output;
    readonly Action close;
    readonly Func<string> readKey;
    readonly Action<string> writeKey;
    readonly Func<string,Voice> makeClient;
    readonly AudioPlaying player;

    SpeechSettings settings;
    IReadOnlyList<Voice.Choice> voices = Array.Empty<Voice.Choice>();
    CancellationTokenSource? operation;
    string error = "";
    bool syncing;

    readonly StackPanel form = new();
    readonly StackPanel voiceSection = new();
    readonly CheckBox enabled = new() { Content="Speak replies",Margin=new(0,6,0,0) };
    readonly ComboBox mode = new();
    readonly CheckBox fallback = new() { Content="Use Windows speech when ElevenLabs key is missing",Margin=new(0,10,0,0) };
    readonly PasswordBox key = new();
    readonly CheckBox remove = new() { Content="Remove saved key",Margin=new(0,8,0,0) };
    readonly TextBox voiceID = new() { MinWidth=300 };
    readonly Button load;
    readonly TextBlock pickerLabel;
    readonly ComboBox picker = new();
    readonly TextBlock selectedVoice;
    readonly ComboBox model = new();
    readonly Button preview;
    readonly ProgressBar progress = new() { IsIndeterminate=true,Width=60,Height=6,Margin=new(0,0,8,0),VerticalAlignment=VerticalAlignment.Center };
    readonly Button stop;
    readonly TextBlock message = new() { Foreground=Ink("#C62828"),TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Margin=new(4,0,8,0) };
    readonly Button cancel;
    readonly Button save;

    /// The load or preview that is running, for callers that wait for it.
    public Task Pending { get; private set; } = Task.CompletedTask;

    public VoicePreferences(SpeechOutput output,Action close,Func<string>? readKey=null,Action<string>? writeKey=null,
        Func<string,Voice>? makeClient=null,AudioPlaying? player=null)
    {
        this.output=output;
        this.close=close;
        this.readKey=readKey ?? (()=>Vault.Read(SpeechSettings.Account));
        this.writeKey=writeKey ?? (value=>Vault.Save(SpeechSettings.Account,value));
        this.makeClient=makeClient ?? (value=>new Voice(value));
        this.player=player ?? new SystemAudioPlayer();
        settings=output.Settings;

        load=Btn("Load voices",LoadVoices);
        preview=Btn("▶  Preview voice",Preview);
        stop=Btn("Stop",Cancel);
        cancel=Btn("Cancel",close);
        cancel.IsCancel=true;
        save=Btn("Save Voice",Save);
        save.IsDefault=true;
        save.Background=Ink("#15171C");
        save.Foreground=Brushes.White;

        var footer=new DockPanel { Margin=new(0,14,0,0),LastChildFill=true };
        var buttons=Row(cancel,save);
        SetDock(buttons,Dock.Right);
        footer.Children.Add(buttons);
        var busy=Row(progress,stop);
        SetDock(busy,Dock.Left);
        footer.Children.Add(busy);
        footer.Children.Add(message);
        SetDock(footer,Dock.Bottom);
        Children.Add(footer);
        var line=new Separator { Margin=new(0,12,0,0) };
        SetDock(line,Dock.Bottom);
        Children.Add(line);
        Children.Add(form);

        Heading("Voice",22);
        Add(form,enabled);
        Heading("Read aloud");
        foreach (var choice in SpeechSelectionModes.AllCases)
            mode.Items.Add(new ComboBoxItem { Content=SpeechSelectionModes.Title(choice),Tag=choice });
        Add(form,mode);
        Add(form,fallback);
        Note("Speech output toggles independently from microphone listening. When set to selected content only, Doom's Magic speaks only items you explicitly ask to read aloud.");

        Heading("ElevenLabs",16);
        Heading("API key · Blank keeps saved key");
        Add(form,key);
        Note("🔒  Stored separately in Windows Credential Manager");
        Add(form,remove);

        form.Children.Add(voiceSection);
        Heading("Voice ID",13,voiceSection);
        var idRow=Row(voiceID,load);
        idRow.HorizontalAlignment=HorizontalAlignment.Left;
        Dress(voiceID);
        voiceSection.Children.Add(idRow);
        pickerLabel=Heading("Voice",13,voiceSection);
        Add(voiceSection,picker);
        selectedVoice=Note("",voiceSection);
        Heading("Speech model",13,voiceSection);
        Add(voiceSection,model);
        preview.HorizontalAlignment=HorizontalAlignment.Left;
        preview.Margin=new(0,12,0,0);
        voiceSection.Children.Add(preview);

        enabled.Click+=(_,_)=>Edit(()=>settings.Enabled=enabled.IsChecked==true);
        fallback.Click+=(_,_)=>Edit(()=>
        {
            settings.FallbackToLocalSpeech=fallback.IsChecked==true;
            if (remove.IsChecked==true && !settings.FallbackToLocalSpeech) settings.Enabled=false;
        });
        mode.SelectionChanged+=(_,_)=>Edit(()=>
        {
            if (mode.SelectedItem is ComboBoxItem { Tag: SpeechSelectionMode chosen }) settings.Mode=chosen;
        });
        key.PasswordChanged+=(_,_)=>Edit(()=>voices=Array.Empty<Voice.Choice>());
        remove.Click+=(_,_)=>Edit(()=>
        {
            if (remove.IsChecked==true && !settings.FallbackToLocalSpeech) settings.Enabled=false;
        });
        voiceID.TextChanged+=(_,_)=>Edit(()=>SelectVoice(voiceID.Text));
        picker.SelectionChanged+=(_,_)=>Edit(()=>
        {
            if (picker.SelectedItem is ComboBoxItem { Tag: string id }) SelectVoice(id);
        });
        model.SelectionChanged+=(_,_)=>Edit(()=>
        {
            if (model.SelectedItem is ComboBoxItem { Tag: string id }) settings.Model=id;
        });
        Unloaded+=(_,_)=>Cancel();
        Sync();
    }

    TextBlock Heading(string text,int size=13,Panel? into=null)
    {
        var block=new TextBlock { Text=text,FontSize=size,Margin=new(2,size>13?18:10,2,6),TextWrapping=TextWrapping.Wrap,
            FontWeight=size>16?FontWeights.Bold:FontWeights.SemiBold,Foreground=Ink("#28303C") };
        (into ?? form).Children.Add(block);
        return block;
    }

    TextBlock Note(string text,Panel? into=null)
    {
        var block=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap,Foreground=Ink("#5C6573"),Margin=new(2,8,2,0) };
        (into ?? form).Children.Add(block);
        return block;
    }

    static void Dress(Control control)
    {
        control.Padding=new(8,6,8,6);
        control.BorderBrush=Ink("#D6DEE7");
    }

    static void Add(Panel panel,Control control)
    {
        if (control is CheckBox) control.VerticalContentAlignment=VerticalAlignment.Center;
        else Dress(control);
        panel.Children.Add(control);
    }

    // Applies one change from a control and redraws, ignoring the changes redrawing itself causes.
    void Edit(Action change)
    {
        if (syncing) return;
        change();
        Sync();
    }

    void SelectVoice(string id)
    {
        settings.VoiceID=id;
        if (voices.FirstOrDefault(voice=>voice.Id==id) is { } match) settings.VoiceName=match.Name;
    }

    void Sync()
    {
        syncing=true;
        try
        {
            bool removing=remove.IsChecked==true;
            enabled.IsChecked=settings.Enabled;
            enabled.IsEnabled=!(removing && !settings.FallbackToLocalSpeech);
            fallback.IsChecked=settings.FallbackToLocalSpeech;
            mode.SelectedItem=mode.Items.Cast<ComboBoxItem>().First(item=>(SpeechSelectionMode)item.Tag==settings.Mode);
            key.IsEnabled=!removing;
            voiceSection.IsEnabled=!removing;
            if (voiceID.Text!=settings.VoiceID) voiceID.Text=settings.VoiceID;

            picker.Items.Clear();
            if (voices.Count>0)
            {
                if (!voices.Any(voice=>voice.Id==settings.VoiceID))
                    picker.Items.Add(new ComboBoxItem { Content=settings.VoiceName.Length==0?"Custom":settings.VoiceName,Tag=settings.VoiceID });
                foreach (var voice in voices) picker.Items.Add(new ComboBoxItem { Content=voice.Name,Tag=voice.Id });
                picker.SelectedItem=picker.Items.Cast<ComboBoxItem>().First(item=>(string)item.Tag==settings.VoiceID);
            }
            picker.Visibility=pickerLabel.Visibility=voices.Count>0?Visibility.Visible:Visibility.Collapsed;
            selectedVoice.Text="Selected voice  ·  "+settings.VoiceName;
            selectedVoice.Visibility=voices.Count==0 && settings.VoiceName.Length>0?Visibility.Visible:Visibility.Collapsed;

            model.Items.Clear();
            foreach (var (title,id) in Models) model.Items.Add(new ComboBoxItem { Content=title,Tag=id });
            if (!Models.Any(known=>known.Id==settings.Model)) model.Items.Add(new ComboBoxItem { Content=settings.Model,Tag=settings.Model });
            model.SelectedItem=model.Items.Cast<ComboBoxItem>().First(item=>(string)item.Tag==settings.Model);

            bool running=operation!=null;
            form.IsEnabled=!running;
            progress.Visibility=stop.Visibility=running?Visibility.Visible:Visibility.Collapsed;
            save.IsEnabled=!running;
            message.Text=error;
        }
        finally { syncing=false; }
    }

    void LoadVoices() => Perform(async (client,token)=>
    {
        voices=await client.Voices(token);
        if (voices.Count==0) error="No voices found. Enter a voice ID.";
        else if (voices.FirstOrDefault(voice=>voice.Id==settings.VoiceID) is { } match) settings.VoiceName=match.Name;
    });

    void Preview() => Perform(async (client,token)=>
    {
        byte[] audio=await client.Audio(PreviewText,settings,token);
        await player.Play(audio,_=>{},token);
    });

    void Cancel()
    {
        operation?.Cancel();
        operation=null;
        Sync();
    }

    Voice Client()
    {
        string input=key.Password.Trim();
        return makeClient(input.Length==0?readKey():input);
    }

    void Perform(Func<Voice,CancellationToken,Task> action)
    {
        error="";
        settings=settings.Normalized();
        var running=new CancellationTokenSource();
        operation=running;
        Sync();
        Pending=Run();
        async Task Run()
        {
            try { await action(Client(),running.Token); }
            catch (Exception e) { if (!running.IsCancellationRequested) error=e.Message; }
            if (running.IsCancellationRequested) return;
            operation=null;
            Sync();
        }
    }

    void Save()
    {
        try
        {
            string input=key.Password.Trim();
            bool removing=remove.IsChecked==true;
            settings=settings.Normalized();
            bool needsElevenLabs=!removing && (input.Length>0 || (settings.Enabled && !settings.FallbackToLocalSpeech));
            if (needsElevenLabs) Client().SpeechRequest("Test",settings).Dispose();
            if (removing || input.Length>0) writeKey(removing?"":input);
            output.Stop();
            output.SetSettings(settings);
            close();
        }
        catch (Exception e)
        {
            error=e.Message;
            Sync();
        }
    }

#if DEBUG
    sealed class Fixture : HttpMessageHandler
    {
        public int Delay;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if (Delay>0) await Task.Delay(Delay,token);
            var uri=request.RequestUri!;
            if (request.Headers.GetValues("xi-api-key").Single()!="fixture") return new(System.Net.HttpStatusCode.Unauthorized);
            if (uri.AbsolutePath=="/v2/voices") return new(System.Net.HttpStatusCode.OK) { Content=new StringContent(
                uri.Query.Contains("next_page_token=more")?"""{"voices":[{"name":"Adam","voice_id":"a"}]}""":
                """{"voices":[{"name":"Bella","voice_id":"b"}],"next_page_token":"more"}""") };
            return new(System.Net.HttpStatusCode.OK) { Content=new ByteArrayContent(new byte[]{1,2,3}) };
        }
    }

    sealed class Recorder : AudioPlaying
    {
        public int Clips;
        public Task Play(byte[] data,Action<double> onLevel,CancellationToken token=default)
        {
            Clips+=data.Length==3?1:0;
            return Task.CompletedTask;
        }
    }

    /// Saves a picture of the whole page for the check report.
    internal static void Picture(FrameworkElement content,string name)
    {
        content.UpdateLayout();
        var bitmap=new System.Windows.Media.Imaging.RenderTargetBitmap(Math.Max(1,(int)content.ActualWidth),
            Math.Max(1,(int)content.ActualHeight),96,96,PixelFormats.Pbgra32);
        var visual=new DrawingVisual();
        using (var context=visual.RenderOpen())
        {
            var area=new Rect(0,0,content.ActualWidth,content.ActualHeight);
            context.DrawRectangle(Brushes.White,null,area);
            context.DrawRectangle(new VisualBrush(content),null,area);
        }
        bitmap.Render(visual);
        var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        string folder=System.IO.Path.Combine(Environment.CurrentDirectory,"artifacts");
        Directory.CreateDirectory(folder);
        using var file=File.Create(System.IO.Path.Combine(folder,name));
        encoder.Save(file);
    }

    static void Click(System.Windows.Controls.Primitives.ButtonBase button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Check]
    static async Task VoicePageLoadsPreviewsAndSaves()
    {
        string stored="";
        int closed=0;
        var fixture=new Fixture();
        var recorder=new Recorder();
        var output=new SpeechOutput(new SpeechSettings(),new UserDefaults(),audioPlayer:recorder,cooldown:TimeSpan.Zero);
        VoicePreferences Page() => new(output,()=>closed++,()=>stored,value=>stored=value,
            value=>new Voice(value,new HttpClient(fixture)),recorder);
        var view=Page();
        var window=new Window { Content=new ScrollViewer { Content=view,Padding=new(26,18,26,18) },Width=640,Height=640,
            Background=Brushes.White,FontSize=14,WindowStartupLocation=WindowStartupLocation.CenterScreen,Topmost=true,ShowActivated=false };
        window.Show();
        try
        {
            await Task.Delay(150);
            Checks.Check(view.enabled.IsChecked==false && view.picker.Visibility==Visibility.Collapsed &&
                view.stop.Visibility==Visibility.Collapsed && ((ComboBoxItem)view.model.SelectedItem).Content is "Flash v2.5" &&
                ((ComboBoxItem)view.mode.SelectedItem).Content is "All final replies","The Voice page opens on the saved settings");
            Picture(view,"voice-preferences-1-initial.png");

            Click(view.load);
            await view.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Checks.Check(view.message.Text=="Enter your ElevenLabs API key in Voice settings." && view.form.IsEnabled,
                "Loading voices without a key asks for the key");

            view.key.Password="fixture";
            fixture.Delay=200;
            Click(view.load);
            Checks.Check(!view.form.IsEnabled && view.stop.Visibility==Visibility.Visible && !view.save.IsEnabled,
                "The page is busy and offers Stop while voices load");
            Picture(view,"voice-preferences-2-loading.png");
            await view.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            fixture.Delay=0;
            Checks.Check(view.message.Text=="" && view.picker.Items.Count==3 && view.picker.Visibility==Visibility.Visible &&
                ((ComboBoxItem)view.picker.SelectedItem).Content is "Custom" && ((ComboBoxItem)view.picker.Items[1]).Content is "Adam",
                "Both pages of voices are listed by name beside the custom voice ID");

            view.picker.SelectedIndex=2;
            Checks.Check(view.voiceID.Text=="b" && view.settings.VoiceName=="Bella" && view.picker.Items.Count==2,
                "Picking a voice fills in its ID and name");
            Picture(view,"voice-preferences-3-voices.png");
            view.model.SelectedIndex=1;
            view.mode.SelectedIndex=1;
            Click(view.preview);
            await view.Pending.WaitAsync(TimeSpan.FromSeconds(5));
            Checks.Check(recorder.Clips==1 && view.message.Text=="","Preview synthesizes one clip and plays it");

            view.voiceID.Text="../other";
            view.enabled.IsChecked=true;
            Click(view.enabled);
            Click(view.save);
            Checks.Check(closed==0 && stored=="" && view.message.Text=="Enter an ElevenLabs voice ID." && !output.Settings.Enabled,
                "An invalid voice ID keeps the page open and saves nothing");
            Picture(view,"voice-preferences-4-invalid.png");

            view.voiceID.Text="b";
            Click(view.save);
            var saved=output.Settings;
            Checks.Check(closed==1 && stored=="fixture" && saved.Enabled && saved.VoiceID=="b" && saved.VoiceName=="Bella" &&
                saved.Model=="eleven_multilingual_v2" && saved.Mode==SpeechSelectionMode.SelectedOnly,
                "Save Voice stores the key in the vault and the settings with the speech output");

            view=Page();
            ((ScrollViewer)window.Content).Content=view;
            await Task.Delay(60);
            fixture.Delay=4000;
            Click(view.load);
            await Task.Delay(60);
            Click(view.stop);
            Checks.Check(view.form.IsEnabled && view.stop.Visibility==Visibility.Collapsed && view.message.Text=="",
                "Stop cancels a slow request and frees the page");
            fixture.Delay=0;
            Checks.Check(view.selectedVoice.Visibility==Visibility.Visible && view.selectedVoice.Text.EndsWith("Bella"),
                "The saved voice name shows before voices are loaded");

            view.remove.IsChecked=true;
            Click(view.remove);
            Checks.Check(view.enabled.IsChecked==false && !view.enabled.IsEnabled && !view.key.IsEnabled && !view.voiceSection.IsEnabled,
                "Removing the key turns spoken replies off unless Windows speech stands in");
            Picture(view,"voice-preferences-5-removing-key.png");
            view.fallback.IsChecked=true;
            Click(view.fallback);
            view.enabled.IsChecked=true;
            Click(view.enabled);
            Click(view.save);
            saved=output.Settings;
            Checks.Check(closed==2 && stored=="" && saved.Enabled && saved.FallbackToLocalSpeech,
                "With Windows speech as fallback, replies stay on after the key is removed");
        }
        finally { window.Close(); }
    }
#endif
}
