#if COMMUNICATION == COMM_BLESERIAL
#include <NimBLEDevice.h> //ZTxPower
#endif
//Host -> glove messages. Always read (no longer only when force feedback is compiled in), non-blocking.
//
//  Z<command> [args]   command, replies with a "Z:..." line. Send "ZHelp" for the list.
//  A<n>B<n>C<n>D<n>E<n> force feedback per finger, 0-1000 (applied when USING_FORCE_FEEDBACK)
//  F<hz>G<seconds>H<0-1> haptic vibration (applied when USING_HAPTIC_MOTOR)

void setReply(const char* text){
  snprintf(commandReply, COMMAND_BUFFER_SIZE, "Z:%s\n", text);
}

void buildInfoReply(){
  snprintf(commandReply, COMMAND_BUFFER_SIZE,
    "Z:info fw=%s name=%s comm=%d mixing=%d splay=%d mux=%d ffb=%d haptic=%d raw=%d analogmax=%d appcal=%d\n",
    FIRMWARE_VERSION, BTSERIAL_DEVICE_NAME, COMMUNICATION, FLEXION_MIXING, USING_SPLAY ? 1 : 0, USING_MULTIPLEXER ? 1 : 0,
    USING_FORCE_FEEDBACK ? 1 : 0, USING_HAPTIC_MOTOR ? 1 : 0, rawMode ? 1 : 0, ANALOG_MAX, hostCalibratedFingers());
}

bool argumentIsOn(char* argument){
  return argument != NULL && (strcmp(argument, "1") == 0 || strcasecmp(argument, "on") == 0 || strcasecmp(argument, "true") == 0);
}

void handleCommand(char* text){
  char* name = strtok(text, " \r\n");
  char* argument = strtok(NULL, " \r\n");
  if (name == NULL) return;

  if (strcasecmp(name, "Info") == 0){
    buildInfoReply();
  }
  else if (strcasecmp(name, "Ping") == 0){
    setReply("pong");
  }
  else if (strcasecmp(name, "Raw") == 0){
    if (argument != NULL) rawMode = argumentIsOn(argument);
    setReply(rawMode ? "raw 1" : "raw 0");
  }
  else if (strcasecmp(name, "Circle") == 0){
    //Circle <finger 0-4> <sinMin> <sinMax> <cosMin> <cosMax>
    char* values[4];
    for (int i = 0; i < 4; i++) values[i] = strtok(NULL, " \r\n");
    bool ok = argument != NULL && values[3] != NULL &&
      setSensorRange(atoi(argument), atoi(values[0]), atoi(values[1]), atoi(values[2]), atoi(values[3]));
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), ok ? "ok circle %s" : "error circle %s", argument != NULL ? argument : "?");
    setReply(reply);
  }
  else if (strcasecmp(name, "Curl") == 0){
    //Curl <finger> <mode 0 off|1 gap|2 turns> <gap angle mrad> <open milliturns> <closed milliturns>
    char* values[4];
    for (int i = 0; i < 4; i++) values[i] = strtok(NULL, " \r\n");
    int finger = argument != NULL ? atoi(argument) : -1;
    bool ok = finger >= 0 && finger < NUM_FINGERS && values[3] != NULL;
    if (ok){
      hostCal.curlMode[finger] = atoi(values[0]);
      hostCal.wrapAngle[finger] = atoi(values[1]) / 1000.0f;
      hostCal.curlOpen[finger] = atoi(values[2]) / 1000.0f;
      hostCal.curlClosed[finger] = atoi(values[3]) / 1000.0f;
      hostZeroPending[finger] = true;
      lastHostTurnsValid[finger] = false;
    }
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), ok ? "ok curl %d" : "error curl %d", finger);
    setReply(reply);
  }
  else if (strcasecmp(name, "Splay") == 0){
    //Splay <finger> <min> <max> <centre>  (raw sensor values; min > max = off)
    char* values[3];
    for (int i = 0; i < 3; i++) values[i] = strtok(NULL, " \r\n");
    int finger = argument != NULL ? atoi(argument) : -1;
    bool ok = finger >= 0 && finger < NUM_FINGERS && values[2] != NULL;
    if (ok){
      hostCal.splayMin[finger] = atoi(values[0]);
      hostCal.splayMax[finger] = atoi(values[1]);
      hostCal.splayCenter[finger] = atoi(values[2]);
      hostCal.splaySet[finger] = hostCal.splayMax[finger] > hostCal.splayMin[finger];
    }
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), ok ? "ok splay %d" : "error splay %d", finger);
    setReply(reply);
  }
  else if (strcasecmp(name, "Zero") == 0){
    //Zero: assume an open hand on the next sample (all fingers).
    //Zero <finger> <turns>: the helper's exact turn zero for a turn-counting finger, in this glove's own turn count
    //(it knows how its zero lines up from the turn counts in raw packets) - no open-hand assumption needed.
    char* turnsText = strtok(NULL, " \r\n");
    char reply[COMMAND_BUFFER_SIZE];
    if (argument != NULL && turnsText != NULL){
      int finger = atoi(argument);
      bool ok = finger >= 0 && finger < NUM_FINGERS;
      if (ok){
        hostZeroTurns[finger] = atoi(turnsText);
        hostZeroPending[finger] = false;
        lastHostTurnsValid[finger] = false;
      }
      snprintf(reply, sizeof(reply), ok ? "ok zero %d" : "error zero %d", finger);
    }
    else {
      for (int i = 0; i < NUM_FINGERS; i++) hostZeroPending[i] = true;
      snprintf(reply, sizeof(reply), "ok zero");
    }
    setReply(reply);
  }
  else if (strcasecmp(name, "Cal") == 0){
    //Cal <finger>: what the glove holds for that finger and where it is now
    int finger = argument != NULL ? atoi(argument) : 0;
    if (finger < 0 || finger >= NUM_FINGERS) finger = 0;
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "cal %d mode=%d wrap=%.3f open=%.3f closed=%.3f zero=%d pending=%d total=%.3f turns=%.3f pos=%d radius=%.2f",
      finger, hostCal.curlMode[finger], hostCal.wrapAngle[finger], hostCal.curlOpen[finger], hostCal.curlClosed[finger],
      hostZeroTurns[finger], hostZeroPending[finger] ? 1 : 0, lastTotalAngle[finger] / (2 * PI), lastHostTurns[finger],
      publishedSnapshot.fingerPos[finger], lastCircleRadius[finger]);
    setReply(reply);
  }
  else if (strcasecmp(name, "SaveCal") == 0){
    saveHostCalibration();
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "ok savecal %d fingers", hostCalibratedFingers());
    setReply(reply);
  }
  else if (strcasecmp(name, "ClearCal") == 0){
    clearHostCalibration();
    setReply("ok clearcal");
  }
  else if (strcasecmp(name, "Calibrate") == 0){
    commandCalibrate = true;
    setReply("ok calibrate");
  }
  else if (strcasecmp(name, "ResetCalibration") == 0){
    commandReset = true;
    commandCalibrate = true;
    setReply("ok resetcalibration");
  }
  else if (strcmp(name, "ClearData") == 0){
    clearFlags();
    setReply("ok cleardata");
  }
  else if (strcmp(name, "SaveInter") == 0){
    #if FLEXION_MIXING == MIXING_SINCOS
    saveIntermediate();
    #endif
    setReply("ok saveinter");
  }
  else if (strcmp(name, "SaveTravel") == 0){
    saveTravel();
    setReply("ok savetravel");
  }
  else if (strcasecmp(name, "Stats") == 0){
    //sensor scans since the last ZStats: rate, average and longest scan time; resets the counters
    static unsigned long lastStatsMillis = 0;
    unsigned long now = millis();
    unsigned long count = scanCount, total = scanMicrosTotal, longest = scanMicrosMax;
    scanCount = 0; scanMicrosTotal = 0; scanMicrosMax = 0;
    unsigned long elapsed = lastStatsMillis == 0 ? 0 : now - lastStatsMillis;
    lastStatsMillis = now;
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "stats scans=%lu persec=%lu scanus=%lu maxus=%lu periodms=%d",
      count, elapsed > 0 ? count * 1000 / elapsed : 0, count > 0 ? total / count : 0, longest, SENSOR_PERIOD_MS);
    setReply(reply);
  }
  else if (strcasecmp(name, "Ref") == 0){
    //Ref [0|1]: supply reference status, optionally turning the correction off/on.
    //Also reads the reference input right after two different channels: a fitted divider reads the same both
    //times, an unconnected input just repeats whatever channel came before it.
    #if USING_SUPPLY_REFERENCE && USING_MULTIPLEXER
    if (argument != NULL) supplyReferenceEnabled = atoi(argument) != 0;
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "ref on=%d now=%d normal=%d correction=%.4f check=%d/%d %s",
      supplyReferenceEnabled ? 1 : 0, (int)supplyReferenceNow, (int)supplyReferenceNormal, supplyCorrection,
      supplyReferenceCheck[0], supplyReferenceCheck[1],
      supplyReferenceConnected ? "connected" : "NOT CONNECTED (reads follow the previous channel)");
    setReply(reply);
    #else
    setReply("error ref not built in (USING_SUPPLY_REFERENCE)");
    #endif
  }
  else if (strcasecmp(name, "Rate") == 0){
    //Rate <ms>: minimum time between finger packets (0 = as fast as the link allows)
    if (argument != NULL) packetIntervalMs = max(0, atoi(argument));
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "ok rate %d ms", packetIntervalMs);
    setReply(reply);
  }
  else if (strcasecmp(name, "TxPower") == 0){
    //TxPower <dBm>: BLE transmit power (about -12..9). Lower = smaller radio bursts, shorter range.
    #if COMMUNICATION == COMM_BLESERIAL
    bool ok = argument != NULL && NimBLEDevice::setPower((int8_t)atoi(argument));
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), ok ? "ok txpower %d" : "error txpower %d", NimBLEDevice::getPower());
    setReply(reply);
    #else
    setReply("error txpower needs BLE");
    #endif
  }
  else if (strcasecmp(name, "Exp") == 0){
    experimentFlags = argument != NULL ? atoi(argument) : 0;
    char reply[COMMAND_BUFFER_SIZE];
    snprintf(reply, sizeof(reply), "ok exp %d", experimentFlags);
    setReply(reply);
  }
  else if (strcasecmp(name, "Noise") == 0){
    //standard deviation x10 of every raw reading since the last ZNoise, per scan (not per packet):
    //thumb sin cos splay, index sin cos splay, ... Then starts a new window.
    char reply[COMMAND_BUFFER_SIZE];
    unsigned long count = noiseSampleCount;
    int kind = argument == NULL ? -1 : (argument[0] == 'f' ? 0 : argument[0] == 'a' ? 1 : -1);
    int length = snprintf(reply, sizeof(reply), kind < 0 ? "noise n=%lu" : kind == 0 ? "noisef n=%lu" : "noisea n=%lu", count);
    for (int i = 0; i < (kind < 0 ? 15 : 10) && count > 1; i++){
      double sum = kind < 0 ? noiseSum[i] : filteredSum[kind][i];
      double squares = kind < 0 ? noiseSumSquares[i] : filteredSumSquares[kind][i];
      double mean = sum / count;
      double variance = squares / count - mean * mean;
      length += snprintf(reply + length, sizeof(reply) - length, " %d", (int)(sqrt(variance > 0 ? variance : 0) * 10 + 0.5));
    }
    if (kind < 0) noiseResetRequested = true; //read "ZNoise f" and "ZNoise a" first, then plain "ZNoise" starts the next window
    setReply(reply);
  }
  else if (strcasecmp(name, "Help") == 0){
    setReply("commands Info Ping Raw<0|1> Circle Curl Splay Zero SaveCal ClearCal Calibrate ResetCalibration ClearData SaveInter SaveTravel Stats Noise Ref Rate TxPower Cal Help");
  }
  else {
    char error[COMMAND_BUFFER_SIZE];
    snprintf(error, sizeof(error), "error unknown command %s", name);
    setReply(error);
  }
}

void startHaptic(float durationSeconds, float amplitude){
  #if USING_HAPTIC_MOTOR
    if (amplitude <= 0 || durationSeconds <= 0) return;
    if (amplitude > 1) amplitude = 1;
    analogWrite(PIN_HAPTIC_MOTOR, (int)(amplitude * 255));
    hapticStopMillis = millis() + (unsigned long)(durationSeconds * 1000);
    if (hapticStopMillis == 0) hapticStopMillis = 1;
  #endif
}

//call every loop: stops the vibration once its duration is over
void updateHaptics(){
  #if USING_HAPTIC_MOTOR
    if (hapticStopMillis != 0 && (long)(millis() - hapticStopMillis) >= 0){
      analogWrite(PIN_HAPTIC_MOTOR, 0);
      hapticStopMillis = 0;
    }
  #endif
}

void handleIncoming(char* line){
  if (line[0] == 'Z'){
    handleCommand(line + 1);
    return;
  }

  //haptic vibration: F<frequency>G<duration>H<amplitude>
  char* durationText = strchr(line, 'G');
  char* amplitudeText = strchr(line, 'H');
  if (durationText != NULL && amplitudeText != NULL){
    startHaptic(atof(durationText + 1), atof(amplitudeText + 1));
    return;
  }

  //force feedback: A..E. The old driver also sent a bare newline after every packet - those never get here.
  #if USING_FORCE_FEEDBACK
  if (strlen(line) >= 5){ //same minimum the old firmware used
    int hapticLimits[5];
    decodeData(line, hapticLimits);
    writeServoHaptics(hapticLimits);
  }
  #endif
}
